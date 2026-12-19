using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LandaDoc.Shared.Models;
using Microsoft.Extensions.Options;

namespace LandaDoc.Payment.Services;

// Access tokens per scope ("dev/ctob", "dev/txn"…), kept until shortly before they expire
// (Makuta's last 300 s). A singleton: the typed HttpClient below is created per use.
public class MakutaTokenCache
{
    private readonly ConcurrentDictionary<string, (string Token, DateTime Until)> _tokens = new();

    public string? Get(string scope) =>
        _tokens.TryGetValue(scope, out var t) && t.Until > DateTime.UtcNow ? t.Token : null;

    public void Set(string scope, string token, int expiresInSeconds) =>
        _tokens[scope] = (token, DateTime.UtcNow.AddSeconds(Math.Max(expiresInSeconds - 30, 10)));

    public void Forget(string scope) => _tokens.TryRemove(scope, out _);
}

// Makuta Payment Gateway, from its public Postman collection (WOLF TECHNOLOGIES, "Makuta Payment
// Gateway(En)"):
//  - token: POST {auth}/oauth2/token, Basic client_id:client_secret, form grant_type=client_credentials
//    and scope=<env>/<operation> → {"access_token","expires_in","token_type":"Bearer"}
//  - create: POST {api}/api/transactions/{ctob|btoc} {"operator","accountNumber","currency","amount",
//    "thirdPartyReference","reason"} → {"id","thirdPartyReference","feeMode","amount","totalFee",
//    "amountDebited","amountCredited","url","qr",…}. LandaDoc always sends "feeMode" ("ADD" by
//    default: Makuta's fee on top of the price, see MakutaOptions.FeeMode); the collection shows
//    feeMode only in answers, so whether the request field is honoured is to be confirmed with Makuta.
//  - retrieve: GET {api}/api/transactions/{id} (scope txn) → the same fields plus "status"
//  - every call: Authorization Bearer, X-Extension (issued by Makuta), X-Signature = base64 RSA
//    signature with LandaDoc's private key. The collection says a GET signs "the exact path of the
//    request"; for a POST it doesn't say, so the exact JSON body sent is signed. RSA PKCS#1 v1.5
//    with SHA-256 is assumed (the usual "SHA256withRSA"); both are to be confirmed with Makuta.
public class MakutaClient(HttpClient http, MakutaTokenCache tokens, IOptions<MakutaOptions> options, ILogger<MakutaClient> log) : IMakutaClient
{
    private readonly MakutaOptions _options = options.Value;

    public Task<MakutaStartResult> CollectAsync(
        string reference, decimal amount, string phoneNumber, MobileMoneyOperator operatorMethod, string reason,
        CancellationToken ct = default) =>
        CreateAsync("ctob", reference, amount, phoneNumber, OperatorCode(operatorMethod), reason, null, ct);

    public Task<MakutaStartResult> CollectByCardAsync(
        string reference, decimal amount, string phoneNumber, string email, string reason,
        CancellationToken ct = default) =>
        CreateAsync("ctob", reference, amount, phoneNumber, VisaCardCode, reason, email, ct);

    public Task<MakutaStartResult> PayOutAsync(
        string reference, decimal amount, string phoneNumber, MobileMoneyOperator operatorMethod, string reason,
        CancellationToken ct = default) =>
        CreateAsync("btoc", reference, amount, phoneNumber, OperatorCode(operatorMethod), reason, null, ct);

    public Task<MakutaStartResult> RefundToCardAsync(
        string reference, decimal amount, string phoneNumber, string email, string reason,
        CancellationToken ct = default) =>
        CreateAsync("btoc", reference, amount, phoneNumber, VisaCardCode, reason, email, ct);

    // Card not present (paid online on Makuta's card page); Visa and Mastercard both go through it
    public const string VisaCardCode = "DRC_VISA_CNP";

    private async Task<MakutaStartResult> CreateAsync(
        string operation, string reference, decimal amount, string phoneNumber, string operatorCode, string reason,
        string? email, CancellationToken ct)
    {
        if (!_options.IsConfigured) return new MakutaStartResult(false, null, "Makuta isn't set up");

        var fields = new Dictionary<string, object>
        {
            ["operator"] = operatorCode,
            ["accountNumber"] = AccountNumber(phoneNumber),
            ["currency"] = string.IsNullOrWhiteSpace(_options.Currency) ? "USD" : _options.Currency.Trim(),
            ["amount"] = Math.Round(amount, 2),
            ["thirdPartyReference"] = reference,
            ["reason"] = reason,
        };
        // Makuta wants the payer's email for a Visa card payment only
        if (email is not null) fields["email"] = email;
        // Fee on top of the price ("ADD" by default), so the full price reaches LandaDoc
        fields["feeMode"] = _options.FeeMode;
        var body = JsonSerializer.Serialize(fields);

        var (response, error) = await SendAsync(operation, HttpMethod.Post, $"/api/transactions/{operation}", body, ct);
        if (response is null) return new MakutaStartResult(false, null, error);

        using (response)
        {
            var json = await ReadJsonAsync(response, ct);
            var id = Text(json, "id");
            var status = Text(json, "status");
            var accepted = response.IsSuccessStatusCode && id is not null && !MakutaStatus.IsFailure(status);
            return new MakutaStartResult(accepted, id,
                accepted ? Message(json) : Message(json) ?? $"Makuta answered HTTP {(int)response.StatusCode}",
                Text(json, "url"),
                accepted ? Fees(json) : null);
        }
    }

    // Makuta sends its amounts as text ("25.75"); numbers are read too
    private static MakutaFees? Fees(JsonElement json)
    {
        var fees = new MakutaFees(Text(json, "feeMode"), Amount(json, "amount"), Amount(json, "totalFee"),
            Amount(json, "amountDebited"), Amount(json, "amountCredited"));
        return fees is { FeeMode: null, TotalFee: null, AmountDebited: null, AmountCredited: null } ? null : fees;
    }

    private static decimal? Amount(JsonElement json, string name) =>
        decimal.TryParse(Text(json, name), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    public async Task<MakutaLookupResult> GetTransactionAsync(string transactionId, CancellationToken ct = default)
    {
        if (!_options.IsConfigured) return new MakutaLookupResult(false, null, null, null, "Makuta isn't set up");

        var (response, error) = await SendAsync("txn", HttpMethod.Get, $"/api/transactions/{Uri.EscapeDataString(transactionId)}", null, ct);
        if (response is null) return new MakutaLookupResult(false, null, null, null, error);

        using (response)
        {
            var json = await ReadJsonAsync(response, ct);
            var status = Text(json, "status");
            if (!response.IsSuccessStatusCode || status is null)
                return new MakutaLookupResult(false, null, null, null, Message(json) ?? $"Makuta answered HTTP {(int)response.StatusCode}");
            return new MakutaLookupResult(true, status, Text(json, "id") ?? transactionId, Text(json, "thirdPartyReference"), Message(json));
        }
    }

    // Sends one signed call. On a 401 the token is fetched again and the call tried once more
    // (a token Makuta dropped before its expiry). Null with the reason when nothing came back.
    private async Task<(HttpResponseMessage? Response, string? Error)> SendAsync(
        string operation, HttpMethod method, string path, string? body, CancellationToken ct)
    {
        string signature;
        try
        {
            signature = Sign(body ?? path);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            log.LogError("Makuta: LandaDoc's private key (Makuta:PrivateKey) can't be used: {Reason}", ex.Message);
            return (null, "Makuta: the signing key isn't set up");
        }

        var scope = _options.Scope(operation);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await TokenAsync(scope, ct);
            if (token.Token is null) return (null, token.Error);

            using var request = new HttpRequestMessage(method, _options.ApiBase + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            request.Headers.TryAddWithoutValidation("X-Signature", signature);
            request.Headers.TryAddWithoutValidation("X-Extension", _options.Extension);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return (null, $"Makuta couldn't be reached ({ex.GetBaseException().Message})");
            }

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                tokens.Forget(scope);
                continue;
            }
            return (response, null);
        }
        return (null, "Makuta refused the access token");
    }

    private async Task<(string? Token, string? Error)> TokenAsync(string scope, CancellationToken ct)
    {
        if (tokens.Get(scope) is { } cached) return (cached, null);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.AuthBase}/oauth2/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["scope"] = scope,
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}")));

        try
        {
            using var response = await http.SendAsync(request, ct);
            var json = await ReadJsonAsync(response, ct);
            var token = Text(json, "access_token");
            if (!response.IsSuccessStatusCode || token is null)
            {
                var reason = Text(json, "error_description") ?? Text(json, "error") ?? $"HTTP {(int)response.StatusCode}";
                log.LogWarning("Makuta refused a token for scope {Scope}: {Reason}", scope, reason);
                return (null, $"Makuta refused the credentials ({reason})");
            }
            var expiresIn = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("expires_in", out var e)
                && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var s) ? s : 300;
            tokens.Set(scope, token, expiresIn);
            return (token, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (null, $"Makuta couldn't be reached ({ex.GetBaseException().Message})");
        }
    }

    // Base64 RSA (PKCS#1 v1.5, SHA-256) signature of the text, with LandaDoc's private key
    public string Sign(string content)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(_options.PrivateKeyPem);
        return Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(content), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(text) ? default : JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    // Makuta's error replies aren't documented: the usual fields are tried
    private static string? Message(JsonElement json) =>
        Text(json, "message") ?? Text(json, "error_description") ?? Text(json, "error") ?? Text(json, "detail");

    // Makuta's operator codes (case-sensitive)
    public static string OperatorCode(MobileMoneyOperator op) => op switch
    {
        MobileMoneyOperator.Mpesa => "DRC_MPESA",
        MobileMoneyOperator.Airtel => "DRC_AIRTEL_MONEY",
        MobileMoneyOperator.Orange => "DRC_ORANGE_MONEY",
        MobileMoneyOperator.Africell => "DRC_AFRIMONEY",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };

    // The collection's sample number is "243827780774": country code then the number, no "+" or
    // leading 0. A number written with its + code (a card payer abroad) keeps its own country.
    public static string AccountNumber(string phoneNumber)
    {
        var digits = new string(phoneNumber.Where(char.IsDigit).ToArray());
        if (phoneNumber.TrimStart().StartsWith('+')) return digits;
        if (digits.StartsWith("243", StringComparison.Ordinal)) return digits;
        return digits.StartsWith('0') ? "243" + digits[1..] : "243" + digits;
    }

    private static string? Text(JsonElement json, string name)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(name, out var v)) return null;
        var text = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
