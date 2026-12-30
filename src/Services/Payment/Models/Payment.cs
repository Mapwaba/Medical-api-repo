using LandaDoc.Shared.Models;

namespace LandaDoc.Payment.Models;

public class Payment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AppointmentId { get; set; }
    public Guid DoctorId { get; set; }
    public Guid PatientId { get; set; }
    // The family member who booked for the patient (null when the patient booked it themselves).
    // Set on the Pending row opened at booking; they may see and pay for it like the patient.
    public Guid? BookedByUserId { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal PlatformFee { get; set; }
    public decimal NetAmount { get; set; }
    public PaymentStatus Status { get; set; } = PaymentStatus.Pending;
    // Set only on the terminal (Completed/Failed) row inserted by a provider's webhook —
    // the Pending row created by BookingCreatedConsumer doesn't know it yet, since the
    // patient picks a provider later, at Initiate time.
    public PaymentProvider? Provider { get; set; }
    public string? ProviderRef { get; set; }
    // Cash at the clinic, on the Completed row of the deposit: what the patient still pays the
    // doctor in cash. Not LandaDoc's money: it's never in the doctor's balance or payouts.
    public decimal? CashDue { get; set; }
    // With CashDue: the 6-digit code the patient gives the doctor when paying the cash, so the
    // doctor can record it as received (CashCollection)
    public string? CashCode { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
