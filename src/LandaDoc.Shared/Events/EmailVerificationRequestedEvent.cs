namespace LandaDoc.Shared.Events;

// Published by the Identity service when someone registering asks for the code that proves their
// email address is theirs (no account exists yet, so there's no user id). The Notification service
// emails Code; it's never stored there or shown in the app. Identity keeps only a hash of it.
public record EmailVerificationRequestedEvent(
    string Email,
    string? FirstName,
    string Code,
    int ValidMinutes,
    string Language,   // "fr" or "en"
    DateTime OccurredAt
);
