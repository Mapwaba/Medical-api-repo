namespace LandaDoc.Shared.Events;

// Published by Payment when Makuta accepted a payment (a mobile money prompt is on the patient's
// phone, or the card page is open): Appointment keeps the unpaid booking until HoldUntil at least,
// so a patient who starts paying near the end of the time to pay isn't released while confirming.
public record PaymentStartedEvent(Guid AppointmentId, DateTime HoldUntil, DateTime OccurredAt);
