using LandaDoc.Shared.Models;

namespace LandaDoc.Shared.Events;

// Published by the Payment service when a booking is paid — or, for Provider = Insurance,
// when the doctor accepts the patient's insurance claim (the insurer pays later).
public record PaymentCompletedEvent(
    Guid AppointmentId,
    Guid DoctorId,
    Guid PatientId,
    DateTime OccurredAt,
    PaymentProvider? Provider = null,
    // Cash at the clinic: what the patient still pays the doctor in cash, and the code they give
    // the doctor with it (sent to the patient side only, never to the doctor)
    decimal? CashDue = null,
    string? CashCode = null
);
