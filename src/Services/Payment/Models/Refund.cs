using LandaDoc.Shared.Models;

namespace LandaDoc.Payment.Models;

// Money owed back to a patient after a cancellation (see CancellationPolicy and RefundService).
// Unlike the payments ledger this row is updated in place as the refund goes out; the ledger gets
// one Refunded row when the refund is decided, so the doctor's balance drops at once.
public class Refund
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AppointmentId { get; set; }
    public Guid DoctorId { get; set; }
    public Guid PatientId { get; set; }
    public Guid PaymentRowId { get; set; }        // the Completed ledger row being refunded
    public decimal Amount { get; set; }           // what goes back
    public decimal PaidAmount { get; set; }       // what was paid
    public int Percent { get; set; }
    public PaymentProvider Provider { get; set; } // Stripe or Makuta: how it goes back
    public RefundStatus Status { get; set; } = RefundStatus.Processing;
    // Mobile money: where it goes back (the number that paid) and who paid
    public string? PhoneNumber { get; set; }
    public MobileMoneyOperator? Operator { get; set; }
    public string? PayerName { get; set; }
    public string? PayerEmail { get; set; }       // card through Makuta: Makuta wants it to refund the card
    // Our reference sent to Makuta ("rf_<refund id N>_<n>"), Makuta's or Stripe's id for the
    // refund, or the reference an admin typed after sending it by hand
    public string? Reference { get; set; }
    public string? ProviderRef { get; set; }
    public string? Note { get; set; }             // why it needs sending by hand, or the admin's note
    public Guid? CompletedByAdminId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastCheckedAt { get; set; }  // last time reconciliation asked Makuta
    public DateTime? CompletedAt { get; set; }
}
