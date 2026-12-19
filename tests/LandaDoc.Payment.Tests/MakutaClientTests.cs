using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LandaDoc.Payment.Tests;

// The Makuta client against the requests and answers its Postman collection documents
public class MakutaClientTests
{
    private sealed record Sent(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string Body);

    // Answers the token endpoint and the API like Makuta, and records every request
    private sealed class FakeMakuta : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];
        public Func<Sent, (HttpStatusCode, string)> Api { get; set; } = _ => (HttpStatusCode.OK, "{}");
        public int TokensIssued { get; private set; }
        public bool RefuseCredentials { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
            var sent = new Sent(request.Method, request.RequestUri!, headers,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            Requests.Add(sent);

            var (status, body) = request.RequestUri!.AbsolutePath == "/oauth2/token"
                ? RefuseCredentials
                    ? (HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""")
                    : (HttpStatusCode.OK, $$"""{"access_token":"tok{{++TokensIssued}}","expires_in":300,"token_type":"Bearer"}""")
                : Api(sent);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static readonly RSA Key = RSA.Create(2048);

    private static MakutaOptions Settings() => new()
    {
        Environment = "dev",
        ClientId = "client",
        ClientSecret = "secret",
        Extension = "ext-1",
        // As a deploy setting would hold it: one line, "\n" for the line breaks
        PrivateKey = Key.ExportPkcs8PrivateKeyPem().Replace("\n", "\\n"),
    };

    private static MakutaClient Client(FakeMakuta handler, MakutaTokenCache? tokens = null, MakutaOptions? options = null) =>
        new(new HttpClient(handler), tokens ?? new MakutaTokenCache(), Options.Create(options ?? Settings()), NullLogger<MakutaClient>.Instance);

    private static bool SignedBy(string content, string signature) =>
        Key.VerifyData(Encoding.UTF8.GetBytes(content), Convert.FromBase64String(signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    private const string Created = """
        {"id":"0197cb6f-776f-7df0-9535-96082bbff7f9","thirdPartyReference":"ref_1","feeMode":"ADD","currency":"USD",
         "amount":"25.00","totalFee":"0.75","amountDebited":"25.75","amountCredited":"25.00","url":null,"qr":null}
        """;

    [Fact]
    public async Task A_payment_asks_for_a_ctob_token_then_sends_the_documented_fields()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created) };

        var result = await Client(handler).CollectAsync("ref_1", 25m, "+243 972 148 867", MobileMoneyOperator.Airtel, "LandaDoc consultation");

        Assert.True(result.Success);
        Assert.Equal("0197cb6f-776f-7df0-9535-96082bbff7f9", result.TransactionId);
        Assert.Null(result.RedirectUrl);

        var token = handler.Requests[0];
        Assert.Equal("https://auth-dev-pg.makuta.cash/oauth2/token", token.Uri.ToString());
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("client:secret")), token.Headers["Authorization"]);
        Assert.Equal("grant_type=client_credentials&scope=dev%2Fctob", token.Body);

        var create = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, create.Method);
        Assert.Equal("https://dev-pg.makuta.cash/api/transactions/ctob", create.Uri.ToString());
        Assert.Equal("Bearer tok1", create.Headers["Authorization"]);
        Assert.Equal("ext-1", create.Headers["X-Extension"]);
        Assert.True(SignedBy(create.Body, create.Headers["X-Signature"]));   // the exact body sent

        var body = JsonSerializer.Deserialize<JsonElement>(create.Body);
        Assert.Equal("DRC_AIRTEL_MONEY", body.GetProperty("operator").GetString());
        Assert.Equal("243972148867", body.GetProperty("accountNumber").GetString());
        Assert.Equal("USD", body.GetProperty("currency").GetString());
        Assert.Equal(25m, body.GetProperty("amount").GetDecimal());
        Assert.Equal("ref_1", body.GetProperty("thirdPartyReference").GetString());
        Assert.Equal("LandaDoc consultation", body.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Makutas_fee_is_asked_on_top_and_its_breakdown_read()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created) };

        var result = await Client(handler).CollectAsync("ref_1", 25m, "0972148867", MobileMoneyOperator.Airtel, "x");

        var body = JsonSerializer.Deserialize<JsonElement>(handler.Requests[1].Body);
        Assert.Equal("ADD", body.GetProperty("feeMode").GetString());
        Assert.Equal(new MakutaFees("ADD", 25m, 0.75m, 25.75m, 25m), result.Fees);
        Assert.True(result.Fees!.IsAdded);
        Assert.True(result.Fees.FullAmountCredited(25m));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]   // e.g. an empty deploy variable
    public async Task A_blank_fee_mode_still_asks_for_ADD(string? setting)
    {
        var options = Settings();
        options.FeeMode = setting!;
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created) };

        await Client(handler, options: options).CollectAsync("ref_1", 25m, "0972148867", MobileMoneyOperator.Airtel, "x");

        Assert.Equal("ADD", JsonSerializer.Deserialize<JsonElement>(handler.Requests[1].Body).GetProperty("feeMode").GetString());
    }

    [Fact]
    public void ADD_is_the_default_fee_mode() =>
        Assert.Equal("ADD", new MakutaOptions().FeeMode);

    [Theory]
    [InlineData("ADD", "25.00", true)]     // fee on top: the doctor's price arrives whole
    [InlineData("SUBTRACT", "24.25", false)] // fee taken out of the price
    [InlineData("ADD", null, true)]        // nothing said about the credit: the mode decides
    [InlineData(null, null, false)]
    public void Whether_the_full_price_reaches_LandaDoc(string? mode, string? credited, bool full) =>
        Assert.Equal(full, new MakutaFees(mode, 25m, 0.75m, null, credited is null ? null : decimal.Parse(credited, System.Globalization.CultureInfo.InvariantCulture))
            .FullAmountCredited(25m));

    [Fact]
    public async Task A_Visa_card_payment_sends_the_card_operator_the_phone_and_the_email()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created.Replace("\"url\":null", "\"url\":\"https://dev-pg.makuta.cash/api/process-cnp-ctob-request/1\"")) };

        var result = await Client(handler).CollectByCardAsync("ref_1", 25.25m, "0810000001", "ruth@example.com", "LandaDoc consultation");

        Assert.Equal("https://dev-pg.makuta.cash/api/process-cnp-ctob-request/1", result.RedirectUrl);
        Assert.Equal("grant_type=client_credentials&scope=dev%2Fctob", handler.Requests[0].Body);
        var body = JsonSerializer.Deserialize<JsonElement>(handler.Requests[1].Body);
        Assert.Equal("DRC_VISA_CNP", body.GetProperty("operator").GetString());
        Assert.Equal("243810000001", body.GetProperty("accountNumber").GetString());   // the phone, not a card number
        Assert.Equal("ruth@example.com", body.GetProperty("email").GetString());
        Assert.Equal("ADD", body.GetProperty("feeMode").GetString());
    }

    [Fact]
    public async Task A_card_refund_is_a_btoc_transaction_to_the_card()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created) };

        var result = await Client(handler).RefundToCardAsync("rf_1_1", 25.25m, "+243810000001", "ruth@example.com", "LandaDoc refund");

        Assert.True(result.Success);
        Assert.Equal("grant_type=client_credentials&scope=dev%2Fbtoc", handler.Requests[0].Body);
        Assert.Equal("/api/transactions/btoc", handler.Requests[1].Uri.AbsolutePath);
        var body = JsonSerializer.Deserialize<JsonElement>(handler.Requests[1].Body);
        Assert.Equal("DRC_VISA_CNP", body.GetProperty("operator").GetString());
        Assert.Equal("243810000001", body.GetProperty("accountNumber").GetString());
        Assert.Equal("ruth@example.com", body.GetProperty("email").GetString());
        Assert.Equal(25.25m, body.GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task Mobile_money_doesnt_send_an_email()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created) };

        await Client(handler).CollectAsync("ref_1", 25m, "0810000001", MobileMoneyOperator.Mpesa, "x");

        Assert.False(JsonSerializer.Deserialize<JsonElement>(handler.Requests[1].Body).TryGetProperty("email", out _));
    }

    [Theory]
    [InlineData("CD", PaymentProvider.MakutaCard, true)]
    [InlineData("FR", PaymentProvider.MakutaCard, true)]
    [InlineData(null, PaymentProvider.MakutaCard, true)]   // no country on file
    [InlineData("CD", PaymentProvider.Stripe, false)]
    [InlineData("FR", PaymentProvider.Stripe, false)]      // Stripe is no longer offered
    [InlineData(null, PaymentProvider.Stripe, false)]
    [InlineData("CD", PaymentProvider.Makuta, true)]
    [InlineData("FR", PaymentProvider.Insurance, true)]
    public void Card_goes_through_Makuta_for_everyone(string? country, PaymentProvider provider, bool allowed) =>
        Assert.Equal(allowed, PaymentMethods.IsAllowed(provider, country));

    [Theory]
    [InlineData("+33612345678", "33612345678")]   // a card payer in France keeps the French code
    [InlineData("+1 202 555 0143", "12025550143")]
    [InlineData("+243827780774", "243827780774")]
    public void A_number_with_its_plus_code_keeps_its_country(string typed, string sent) =>
        Assert.Equal(sent, MakutaClient.AccountNumber(typed));

    [Fact]
    public async Task A_refund_is_a_btoc_transaction()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created) };

        await Client(handler).PayOutAsync("rf_1_1", 12.5m, "0810000001", MobileMoneyOperator.Mpesa, "LandaDoc refund");

        Assert.Equal("grant_type=client_credentials&scope=dev%2Fbtoc", handler.Requests[0].Body);
        Assert.Equal("/api/transactions/btoc", handler.Requests[1].Uri.AbsolutePath);
        var body = JsonSerializer.Deserialize<JsonElement>(handler.Requests[1].Body);
        Assert.Equal("DRC_MPESA", body.GetProperty("operator").GetString());
        Assert.Equal("243810000001", body.GetProperty("accountNumber").GetString());
        Assert.Equal(12.5m, body.GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task A_token_is_reused_until_it_expires()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created) };
        var tokens = new MakutaTokenCache();

        await Client(handler, tokens).CollectAsync("a", 1m, "0810000001", MobileMoneyOperator.Mpesa, "x");
        await Client(handler, tokens).CollectAsync("b", 1m, "0810000001", MobileMoneyOperator.Mpesa, "x");

        Assert.Equal(1, handler.TokensIssued);
    }

    [Fact]
    public async Task A_token_Makuta_dropped_is_fetched_again_once()
    {
        var calls = 0;
        var handler = new FakeMakuta { Api = _ => ++calls == 1 ? (HttpStatusCode.Unauthorized, "{}") : (HttpStatusCode.OK, Created) };

        var result = await Client(handler).CollectAsync("a", 1m, "0810000001", MobileMoneyOperator.Mpesa, "x");

        Assert.True(result.Success);
        Assert.Equal(2, handler.TokensIssued);
    }

    [Fact]
    public async Task Refused_credentials_say_so()
    {
        var handler = new FakeMakuta { RefuseCredentials = true };

        var result = await Client(handler).CollectAsync("a", 1m, "0810000001", MobileMoneyOperator.Mpesa, "x");

        Assert.False(result.Success);
        Assert.Contains("invalid_client", result.Message);
        Assert.Single(handler.Requests);   // no transaction sent
    }

    [Fact]
    public async Task A_refused_transaction_carries_Makutas_message()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.BadRequest, """{"message":"Invalid account number"}""") };

        var result = await Client(handler).CollectAsync("a", 1m, "0810000001", MobileMoneyOperator.Mpesa, "x");

        Assert.False(result.Success);
        Assert.Equal("Invalid account number", result.Message);
    }

    [Fact]
    public async Task A_confirmation_page_is_passed_on()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created.Replace("\"url\":null", "\"url\":\"https://dev-pg.makuta.cash/confirm/1\"")) };

        var result = await Client(handler).CollectAsync("a", 1m, "0810000001", MobileMoneyOperator.Orange, "x");

        Assert.Equal("https://dev-pg.makuta.cash/confirm/1", result.RedirectUrl);
    }

    [Fact]
    public async Task A_lookup_uses_a_txn_token_and_signs_the_path()
    {
        var handler = new FakeMakuta
        {
            Api = _ => (HttpStatusCode.OK, """
                {"id":"txn-9","thirdPartyReference":"ref_1","feeMode":"ADD","currency":"USD","amount":"3.00","status":"TS","otp":null}
                """),
        };

        var found = await Client(handler).GetTransactionAsync("txn-9");

        Assert.Equal(new MakutaLookupResult(true, "TS", "txn-9", "ref_1", null), found);
        Assert.True(found.IsFinal);
        Assert.Equal("grant_type=client_credentials&scope=dev%2Ftxn", handler.Requests[0].Body);
        var get = handler.Requests[1];
        Assert.Equal(HttpMethod.Get, get.Method);
        Assert.Equal("https://dev-pg.makuta.cash/api/transactions/txn-9", get.Uri.ToString());
        Assert.True(SignedBy("/api/transactions/txn-9", get.Headers["X-Signature"]));
    }

    [Fact]
    public async Task An_unknown_transaction_is_not_found()
    {
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.NotFound, """{"message":"Transaction not found"}""") };

        var found = await Client(handler).GetTransactionAsync("nope");

        Assert.False(found.Found);
        Assert.Equal("Transaction not found", found.Description);
    }

    [Fact]
    public async Task Production_uses_Makutas_production_addresses()
    {
        var options = Settings();
        options.Environment = "prod";
        var handler = new FakeMakuta { Api = _ => (HttpStatusCode.OK, Created) };

        await Client(handler, options: options).CollectAsync("a", 1m, "0810000001", MobileMoneyOperator.Mpesa, "x");

        Assert.Equal("https://auth-pg.makuta.cash/oauth2/token", handler.Requests[0].Uri.ToString());
        Assert.Equal("grant_type=client_credentials&scope=prod%2Fctob", handler.Requests[0].Body);
        Assert.Equal("https://pg.makuta.cash/api/transactions/ctob", handler.Requests[1].Uri.ToString());
    }

    [Fact]
    public async Task Without_credentials_nothing_is_sent()
    {
        var handler = new FakeMakuta();

        var result = await Client(handler, options: new MakutaOptions()).CollectAsync("a", 1m, "0810000001", MobileMoneyOperator.Mpesa, "x");

        Assert.False(result.Success);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task An_unusable_private_key_sends_nothing()
    {
        var options = Settings();
        options.PrivateKey = "not a key";
        var handler = new FakeMakuta();

        var result = await Client(handler, options: options).CollectAsync("a", 1m, "0810000001", MobileMoneyOperator.Mpesa, "x");

        Assert.False(result.Success);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(MobileMoneyOperator.Mpesa, "DRC_MPESA")]
    [InlineData(MobileMoneyOperator.Airtel, "DRC_AIRTEL_MONEY")]
    [InlineData(MobileMoneyOperator.Orange, "DRC_ORANGE_MONEY")]
    [InlineData(MobileMoneyOperator.Africell, "DRC_AFRIMONEY")]
    public void Operators_use_Makutas_codes(MobileMoneyOperator op, string code) =>
        Assert.Equal(code, MakutaClient.OperatorCode(op));

    [Theory]
    [InlineData("+243827780774", "243827780774")]
    [InlineData("0827780774", "243827780774")]
    [InlineData("827780774", "243827780774")]
    [InlineData("243 82 778 0774", "243827780774")]
    public void Numbers_are_sent_as_243_then_the_number(string typed, string sent) =>
        Assert.Equal(sent, MakutaClient.AccountNumber(typed));

    [Theory]
    [InlineData("TS", true, true)]
    [InlineData("TF", true, false)]
    [InlineData("TP", false, false)]
    [InlineData(null, false, false)]
    public void Statuses_read_as_documented(string? status, bool final, bool success)
    {
        Assert.Equal(final, MakutaStatus.IsFinal(status));
        Assert.Equal(success, MakutaStatus.IsSuccess(status));
    }
}
