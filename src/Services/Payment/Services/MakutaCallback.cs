using System.Text.Json;

namespace LandaDoc.Payment.Services;

// Makuta's transaction callback, as its Postman collection documents it:
// {"scope":"ctob","status":"TS"|"TF"|"TP","message":"…","txnId":"…","callbackReference":"…"}
// It carries no signature, so only txnId is used to find the transaction; the outcome recorded is
// the one a lookup at Makuta returns.
public record MakutaCallback(string? TxnId, string? Status, string? Message, string? Scope, string? CallbackReference)
{
    public static MakutaCallback From(JsonElement payload) => new(
        Text(payload, "txnId"),
        Text(payload, "status"),
        Text(payload, "message"),
        Text(payload, "scope"),
        Text(payload, "callbackReference"));

    private static string? Text(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;
}
