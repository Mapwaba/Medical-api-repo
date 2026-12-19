using LandaDoc.Shared.Models;

namespace LandaDoc.Shared.Events;

// Published by Payment once a cancellation refund is on its way back to the patient: refunded
// to their card by Stripe, sent to their phone through Makuta, or sent by hand by an admin.
public record RefundCompletedEvent(
    Guid AppointmentId,
    Guid PatientId,
    decimal Amount,
    PaymentProvider Provider,
    DateTime OccurredAt
);
