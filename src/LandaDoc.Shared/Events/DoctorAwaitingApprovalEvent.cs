namespace LandaDoc.Shared.Events;

// Published by the Admin service when a doctor creates their own profile and it waits as Pending.
// The Notification service consumes it to ring the bell of every admin signed in to the Admin website.
public record DoctorAwaitingApprovalEvent(
    Guid DoctorProfileId,
    Guid UserId,
    string FirstName,
    string LastName,
    string Specialty,
    DateTime CreatedAt
);
