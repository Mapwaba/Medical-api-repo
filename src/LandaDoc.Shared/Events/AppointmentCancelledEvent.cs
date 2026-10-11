using LandaDoc.Shared.Models;

namespace LandaDoc.Shared.Events;

// Published by Appointment when the patient (or the family member who booked) or the doctor
// cancels. RefundPercent follows CancellationPolicy; Payment applies it to whatever was paid
// (nothing to refund for an unpaid booking, and an insurance claim is simply voided).
// WasPaid: the booking was confirmed (paid, or covered by an approved insurance claim).
public record AppointmentCancelledEvent(
    Guid AppointmentId,
    Guid DoctorId,
    Guid PatientId,
    CancelledBy CancelledBy,
    int RefundPercent,
    bool WasPaid,
    DateTime SlotStart,
    string? Reason,
    DateTime OccurredAt
);
