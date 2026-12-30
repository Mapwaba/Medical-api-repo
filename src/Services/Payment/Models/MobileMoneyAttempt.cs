using LandaDoc.Shared.Models;

namespace LandaDoc.Payment.Models;

// One mobile money prompt sent through Makuta. The ledger only learns the outcome when Makuta
// calls back, so the prompt is remembered here: the reconciliation job asks Makuta about attempts
// still unresolved (a callback that never arrived, e.g. while this service slept), and callbacks
// are matched to the payment through it.
public class MobileMoneyAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PaymentId { get; set; }          // the Pending ledger row being paid
    public string Reference { get; set; } = "";  // ours, Makuta's thirdPartyReference: "<payment id N>_<guid N>"
    public string? ProviderTransactionId { get; set; } // Makuta's transaction "id" from its first reply
    // The mobile money operator; null for a Visa card payment through Makuta's card page
    // (PaymentProvider.MakutaCard), which is kept here the same way
    public MobileMoneyOperator? Operator { get; set; }
    public bool IsCard => Operator is null;
    // The number prompted and the payer's name as typed at checkout: a cancellation refund goes
    // back to that number (null for prompts sent before this was recorded)
    public string? PhoneNumber { get; set; }
    public string? PayerName { get; set; }
    // Card through Makuta only: the email Makuta was given (needed again to refund the card)
    public string? PayerEmail { get; set; }
    // The doctor's price, which the doctor receives in full; with cash at the clinic, the deposit
    // (the part paid online, which the doctor receives in full)
    public decimal Amount { get; set; }
    // Cash at the clinic: what the patient pays the doctor in cash on the day (price - deposit).
    // Null for a payment of the whole price.
    public decimal? CashDue { get; set; }
    // LandaDoc's 1% added on top of the price (MobileMoneyFees); Makuta was asked for Amount +
    // LandaDocFee. Null for prompts sent before fees were added on top.
    public decimal? LandaDocFee { get; set; }
    // Makuta's fee breakdown from its first answer (null when it didn't give one): "ADD" means the
    // patient was debited Amount + Fee and LandaDoc credited the whole Amount
    public string? FeeMode { get; set; }
    public decimal? Fee { get; set; }
    public decimal? AmountDebited { get; set; }   // what the patient pays in all
    public decimal? AmountCredited { get; set; }  // what reaches LandaDoc
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastCheckedAt { get; set; } // last time the reconciliation job asked Makuta
    public DateTime? ResolvedAt { get; set; }    // set once a Completed/Failed row was recorded
    public string? Outcome { get; set; }         // Makuta's final status ("TS" paid / "TF" failed)
}
