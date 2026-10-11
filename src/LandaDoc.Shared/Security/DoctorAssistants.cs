using System.Security.Claims;

namespace LandaDoc.Shared.Security;

// A doctor's assistant (role "Assistant") signs in to the Doctor app with their own account and
// works on that one doctor's appointments, schedule and payments. Their access token carries the
// doctor's id in DoctorIdClaim; the endpoints open to assistants act on that doctor through
// DoctorIdOf. Everything else stays doctor-only.
public static class DoctorAssistants
{
    public const string Role = "Assistant";
    public const string DoctorAndAssistant = "Doctor,Assistant";
    public const string DoctorIdClaim = "doctor_id";

    // The doctor the caller works for: themselves for a doctor, their doctor for an assistant
    public static Guid DoctorIdOf(ClaimsPrincipal user) =>
        Guid.Parse(user.IsInRole(Role)
            ? user.FindFirst(DoctorIdClaim)!.Value
            : user.FindFirst(ClaimTypes.NameIdentifier)!.Value);
}
