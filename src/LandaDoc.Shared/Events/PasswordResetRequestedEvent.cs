namespace LandaDoc.Shared.Events;

// Published by the Identity service when someone who forgot their password asks for a code.
// The Notification service sends Code by email and, when there's a phone, by SMS; it's never
// stored there or shown in the app's notification list. Identity keeps only a hash of it.
public record PasswordResetRequestedEvent(
    Guid UserId,
    string Email,
    string? Phone,
    string FirstName,
    string Code,
    int ValidMinutes,
    DateTime OccurredAt
);
