namespace LandaDoc.Shared.Events;

// The doctor (or their assistant) recorded the cash left to pay at the clinic as received, with
// the patient's code. The patient side is told, and their open pages update.
public record CashCollectedEvent(
    Guid AppointmentId,
    Guid DoctorId,
    Guid PatientId,
    decimal Amount,
    DateTime CollectedAt
);
