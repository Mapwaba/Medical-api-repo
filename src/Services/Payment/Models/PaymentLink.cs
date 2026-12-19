namespace LandaDoc.Payment.Models;

// A link the patient (or whoever booked) sends to someone else, who pays the booking on a public
// page without a LandaDoc account. One per booking. Whoever has the token can pay (and only pay):
// it is 256 random bits, so it can't be guessed. The appointment details are copied when the link
// is made (Payment has no read-model of appointments), and the time follows a reschedule. The
// public page reads the doctor's name and place from Search, like the doctor's profile page.
public class PaymentLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Token { get; set; } = "";
    public Guid PaymentId { get; set; }          // the booking's Pending ledger row
    public Guid AppointmentId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public Guid DoctorId { get; set; }
    public Guid? ClinicId { get; set; }          // the establishment chosen when booking
    public string? PatientName { get; set; }     // shortened for the public page ("Ruth M.")
    public DateTime? SlotStart { get; set; }     // the doctor's clock, like the appointment
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    // Payments started through the link (capped, since anyone holding it can send prompts)
    public int Attempts { get; set; }
}
