namespace LandaDoc.Payment.Services;

// LandaDoc's Makuta Payment Gateway account (section "Makuta"). Makuta issues the client id/secret
// and the X-Extension; LandaDoc makes an RSA key pair and gives Makuta the public half, which it
// uses to check the X-Signature on every request. The callback URL isn't sent per request: it is
// given to Makuta once, at onboarding (<Payment service>/api/payments/webhook/makuta).
public class MakutaOptions
{
    // "dev" (Makuta's test environment) or "prod" (real money): picks the default addresses and
    // is the first half of every token scope ("dev/ctob", "prod/txn"…)
    public string Environment { get; set; } = "prod";
    // Left blank, the documented addresses for Environment are used
    public string BaseUrl { get; set; } = "";
    public string AuthUrl { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string Extension { get; set; } = "";
    // PEM text of LandaDoc's private RSA key. A deploy setting can hold it on one line with "\n"
    // where the line breaks go.
    public string PrivateKey { get; set; } = "";
    public string Currency { get; set; } = "USD";
    // Who pays Makuta's fee. Always "ADD" unless another mode is set on purpose: the fee is added
    // on top of the price, so the patient pays price + fee and LandaDoc receives the full price
    // for the doctor. A blank setting (an empty deploy variable, say) still means "ADD".
    public const string AddFeeMode = "ADD";
    private string _feeMode = AddFeeMode;
    public string FeeMode
    {
        get => _feeMode;
        set => _feeMode = string.IsNullOrWhiteSpace(value) ? AddFeeMode : value.Trim().ToUpperInvariant();
    }

    public bool IsDev => string.Equals(Environment?.Trim(), "dev", StringComparison.OrdinalIgnoreCase);
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public string ApiBase => (string.IsNullOrWhiteSpace(BaseUrl)
        ? IsDev ? "https://dev-pg.makuta.cash" : "https://pg.makuta.cash"
        : BaseUrl.Trim()).TrimEnd('/');
    public string AuthBase => (string.IsNullOrWhiteSpace(AuthUrl)
        ? IsDev ? "https://auth-dev-pg.makuta.cash" : "https://auth-pg.makuta.cash"
        : AuthUrl.Trim()).TrimEnd('/');

    public string Scope(string operation) => $"{(IsDev ? "dev" : "prod")}/{operation}";

    public string PrivateKeyPem => PrivateKey.Replace("\\n", "\n").Trim();
}
