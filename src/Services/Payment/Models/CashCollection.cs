namespace LandaDoc.Payment.Models;

// The cash left to pay at the clinic, recorded as received by the doctor or their assistant with
// the code the patient gave them (one per appointment). Not LandaDoc's money: it never enters the
// doctor's balance or payouts; it's only counted in the reports.
public class CashCollection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AppointmentId { get; set; }
    public Guid DoctorId { get; set; }
    public Guid PatientId { get; set; }
    public decimal Amount { get; set; }
    public Guid RecordedByUserId { get; set; }   // the doctor, or their assistant
    public DateTime CollectedAt { get; set; } = DateTime.UtcNow;
}
