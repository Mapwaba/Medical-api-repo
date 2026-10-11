using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Models;
using Microsoft.Extensions.Options;

namespace LandaDoc.Payment.Services;

// Confirmed against a real sandbox request (not just the public doc site, which turned out
// to describe a different host/version and an extra token step that the real API doesn't
// have): merchant_id + merchant_secrete travel in the JSON body of every call to the single
// gateway endpoint — no separate token exchange, no Authorization header.
public class MokoAfrikaClient(HttpClient http, IOptions<MokoAfrikaOptions> options) : IMokoAfrikaClient
{
    private readonly MokoAfrikaOptions _options = options.Value;

    public Task<MokoDebitResult> InitiateDebitAsync(
        string reference, decimal amount, string phoneNumber, MobileMoneyOperator operatorMethod,
        string firstName, string lastName, string email, string callbackUrl) =>
        SendAsync("debit", reference, amount, phoneNumber, operatorMethod, firstName, lastName, email, callbackUrl);

    // Same request as a debit with action "credit" (FreshPay's PayDRC document): the money leaves
    // LandaDoc's credit wallet for that operator, so it fails when that wallet is short
    public Task<MokoDebitResult> InitiateCreditAsync(
        string reference, decimal amount, string phoneNumber, MobileMoneyOperator operatorMethod,
        string firstName, string lastName, string email, string callbackUrl) =>
        SendAsync("credit", reference, amount, phoneNumber, operatorMethod, firstName, lastName, email, callbackUrl);

    private async Task<MokoDebitResult> SendAsync(
        string action, string reference, decimal amount, string phoneNumber, MobileMoneyOperator operatorMethod,
        string firstName, string lastName, string email, string callbackUrl)
    {
        var payload = new Dictionary<string, string?>
        {
            ["merchant_id"] = _options.MerchantId,
            ["merchant_secrete"] = _options.MerchantSecret,
            ["action"] = action,
            ["method"] = MethodName(operatorMethod),
            ["amount"] = amount.ToString("0.##", CultureInfo.InvariantCulture),
            ["currency"] = "USD",
            ["customer_number"] = NormalizePhoneNumber(phoneNumber),
            ["reference"] = reference,
            ["firstname"] = firstName,
            ["lastname"] = lastName,
            // FreshPay's PayDRC document spells it "e-mail"; the sandbox request this client was
            // first checked against used "email". Both are sent until FreshPay confirms which.
            ["email"] = email,
            ["e-mail"] = email,
            ["callback_url"] = callbackUrl
        };

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync("", payload);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new MokoDebitResult(false, null, $"FreshPay couldn't be reached ({ex.GetBaseException().Message})");
        }

        JsonElement body;
        try
        {
            body = await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        catch (JsonException)
        {
            return new MokoDebitResult(false, null, $"FreshPay answered HTTP {(int)response.StatusCode}");
        }

        // The reply only acknowledges the request: usually "Success", but a prompt still waiting on
        // the operator can come back as "Pending". Only an explicit error is a refusal; the outcome
        // arrives later (callback or verify). Refusals carry "Comment", or "detail" for a malformed request.
        var status = Text(body, "Status");
        var refused = string.Equals(status, "Error", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase);
        return new MokoDebitResult(response.IsSuccessStatusCode && status is not null && !refused,
            Text(body, "Transaction_id"), Text(body, "Comment") ?? Text(body, "detail"));
    }

    // FreshPay replies {"Status":"Success","Comment":"Transaction Found","Trans_Status":..., "Transaction_id":...}
    // when it knows the transaction, and {"Status":"Error","resultCodeError":404,...} when it doesn't.
    // Errors are read from the body whatever the HTTP status, since FreshPay uses both.
    public async Task<MokoVerifyResult> VerifyAsync(string reference, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, string?>
        {
            ["merchant_id"] = _options.MerchantId,
            ["merchant_secrete"] = _options.MerchantSecret,
            ["action"] = "verify",
            ["reference"] = reference
        };

        JsonElement body;
        try
        {
            var response = await http.PostAsJsonAsync("", payload, ct);
            body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new MokoVerifyResult(false, null, null, ex.GetBaseException().Message);
        }

        if (body.ValueKind != JsonValueKind.Object || !string.Equals(Text(body, "Status"), "Success", StringComparison.OrdinalIgnoreCase))
            return new MokoVerifyResult(false, null, null, Text(body, "Comment") ?? Text(body, "resultCodeErrorDescription"));

        return new MokoVerifyResult(true,
            Text(body, "Trans_Status"),
            Text(body, "Transaction_id") ?? Text(body, "PayDRC_Reference"),
            Text(body, "Trans_Status_Description"));
    }

    // POST <api>/account/balance (next to <api>/gateway) with the merchant's credentials. The live
    // API answers {"Status":"Success","balances":[{"operator","currency","wallet_type","amount"}]};
    // its older Postman collection shows a bare list of {"Operator","Wallet_Type","Balance","Currency"}
    // with the amount as text. Both are read; null when FreshPay can't be reached or refuses.
    public async Task<List<MobileMoneyWalletDto>?> GetBalancesAsync(CancellationToken ct = default)
    {
        var gateway = http.BaseAddress!.AbsoluteUri.TrimEnd('/');
        var api = gateway.EndsWith("/gateway", StringComparison.OrdinalIgnoreCase) ? gateway[..^"/gateway".Length] : gateway;
        var payload = new Dictionary<string, string?>
        {
            ["merchant_id"] = _options.MerchantId,
            ["merchant_secrete"] = _options.MerchantSecret,
        };

        JsonElement body;
        try
        {
            var response = await http.PostAsJsonAsync($"{api}/account/balance", payload, ct);
            if (!response.IsSuccessStatusCode) return null;
            body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }

        var list = body.ValueKind == JsonValueKind.Array ? body
            : body.ValueKind == JsonValueKind.Object && body.TryGetProperty("balances", out var b) && b.ValueKind == JsonValueKind.Array ? b
            : default;
        if (list.ValueKind != JsonValueKind.Array) return null;

        return list.EnumerateArray()
            .Where(w => w.ValueKind == JsonValueKind.Object)
            .Select(w => new MobileMoneyWalletDto(
                Text(w, "operator") ?? Text(w, "Operator") ?? "?",
                Text(w, "currency") ?? Text(w, "Currency") ?? "?",
                (Text(w, "wallet_type") ?? Text(w, "Wallet_Type") ?? "?").ToLowerInvariant(),
                Number(w, "amount") ?? Number(w, "Balance") ?? 0m))
            .ToList();
    }

    // A number FreshPay may send as a number or as text ("0.33500000000000085")
    private static decimal? Number(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n)) return n;
        return v.ValueKind == JsonValueKind.String
            && decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : null;
    }

    // FreshPay's "method" values: airtel, orange, mpesa, afrimoney (Africell's service)
    public static string MethodName(MobileMoneyOperator op) => op switch
    {
        MobileMoneyOperator.Africell => "afrimoney",
        _ => op.ToString().ToLowerInvariant(),
    };

    private static string? Text(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    public bool VerifySignature(string encryptedData, string signature)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_options.HmacKey));
        var computed = hmac.ComputeHash(Encoding.UTF8.GetBytes(encryptedData));
        var computedHex = Convert.ToHexString(computed).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(computedHex), Encoding.UTF8.GetBytes(signature.Trim().ToLowerInvariant()));
    }

    public string Decrypt(string encryptedData)
    {
        var encryptedBytes = Convert.FromBase64String(encryptedData);
        var keyBytes = Encoding.UTF8.GetBytes(_options.AesKey);

        using var aes = Aes.Create();
        aes.Key = keyBytes;
        aes.IV = keyBytes; // per Moko Afrika's documented scheme — IV equals the AES key
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var decryptor = aes.CreateDecryptor();
        var decrypted = decryptor.TransformFinalBlock(encryptedBytes, 0, encryptedBytes.Length);
        return Encoding.UTF8.GetString(decrypted);
    }

    // The confirmed sandbox sample sends the number as "243970000000" — 243 prefix, no
    // leading 0 — so normalize toward that shape rather than reject other formats.
    public static string NormalizePhoneNumber(string phoneNumber)
    {
        var digits = new string(phoneNumber.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("243", StringComparison.Ordinal)) return digits;
        return digits.StartsWith('0') ? "243" + digits[1..] : "243" + digits;
    }
}
