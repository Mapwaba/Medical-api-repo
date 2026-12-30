namespace LandaDoc.Shared.Events;

// The patient didn't come to a paid appointment; the doctor (or their assistant) marked it after
// the start time. Nothing is refunded: the payment or deposit stays with the doctor.
public record AppointmentNoShowEvent(
    Guid AppointmentId,
    Guid DoctorId,
    Guid PatientId,
    DateTime SlotStart,
    DateTime OccurredAt
);
