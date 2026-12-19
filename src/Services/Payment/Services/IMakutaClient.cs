using LandaDoc.Shared.Models;

namespace LandaDoc.Payment.Services;

// Makuta's answer to a new transaction. Success only means Makuta accepted it: the outcome comes
// later (callback, or a lookup). TransactionId is Makuta's "id"; RedirectUrl is the "url" some
// operators need the customer to open to confirm (null for a phone prompt); Fees is how Makuta
// charged its fee.
public record MakutaStartResult(bool Success, string? TransactionId, string? Message, string? RedirectUrl = null, MakutaFees? Fees = null);

// Makuta's fee breakdown from its answer: {"feeMode":"ADD","amount":"25.00","totalFee":"0.75",
// "amountDebited":"25.75","amountCredited":"25.00"}. In "ADD" mode the customer is debited
// amount + fee and LandaDoc is credited the full amount; otherwise the fee comes out of it.
public record MakutaFees(string? FeeMode, decimal? Amount, decimal? TotalFee, decimal? AmountDebited, decimal? AmountCredited)
{
    public bool IsAdded => string.Equals(FeeMode?.Trim(), MakutaOptions.AddFeeMode, StringComparison.OrdinalIgnoreCase);

    // Whether LandaDoc gets the whole price (so the doctor's share is intact). Unknown when
    // Makuta didn't say what it credits; then the fee mode decides.
    public bool FullAmountCredited(decimal price) => AmountCredited is { } credited ? credited >= price : IsAdded;
}

// What Makuta says about a transaction. Found is false when Makuta doesn't know it or couldn't be
// reached. Reference is our thirdPartyReference, Status Makuta's code (TS, TF or TP).
public record MakutaLookupResult(bool Found, string? Status, string? TransactionId, string? Reference, string? Description)
{
    public bool IsFinal => MakutaStatus.IsFinal(Status);
}

public interface IMakutaClient
{
    // Customer to business ("ctob"): the patient approves a prompt on their phone and pays LandaDoc
    Task<MakutaStartResult> CollectAsync(
        string reference, decimal amount, string phoneNumber, MobileMoneyOperator operatorMethod, string reason,
        CancellationToken ct = default);

    // Customer to business by Visa card ("ctob", operator DRC_VISA_CNP): Makuta answers with the
    // url of its card page, which the patient opens to type the card in. Makuta wants the payer's
    // phone number (not the card number) and email.
    Task<MakutaStartResult> CollectByCardAsync(
        string reference, decimal amount, string phoneNumber, string email, string reason,
        CancellationToken ct = default);

    // Business to customer ("btoc"): LandaDoc sends money to a phone, e.g. a cancellation refund
    // back to the number that paid
    Task<MakutaStartResult> PayOutAsync(
        string reference, decimal amount, string phoneNumber, MobileMoneyOperator operatorMethod, string reason,
        CancellationToken ct = default);

    // Business to customer ("btoc") to a card (operator DRC_VISA_CNP, Visa or Mastercard): a
    // cancellation refund back to the card that paid, found by the payer's phone and email as
    // given when paying. Makuta's collection doesn't document card refunds: the request shape is
    // the documented btoc one with the card operator, to be confirmed with Makuta.
    Task<MakutaStartResult> RefundToCardAsync(
        string reference, decimal amount, string phoneNumber, string email, string reason,
        CancellationToken ct = default);

    // GET /api/transactions/{id} by Makuta's transaction id (scope "txn")
    Task<MakutaLookupResult> GetTransactionAsync(string transactionId, CancellationToken ct = default);
}

// Makuta's transaction statuses: TS success, TF failed, TP still pending
public static class MakutaStatus
{
    public const string Success = "TS";
    public const string Failed = "TF";
    public const string Pending = "TP";

    public static bool IsSuccess(string? status) => string.Equals(status?.Trim(), Success, StringComparison.OrdinalIgnoreCase);
    public static bool IsFailure(string? status) => string.Equals(status?.Trim(), Failed, StringComparison.OrdinalIgnoreCase);
    public static bool IsFinal(string? status) => IsSuccess(status) || IsFailure(status);
}
