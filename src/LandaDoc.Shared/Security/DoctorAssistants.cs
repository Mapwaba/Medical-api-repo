using System.Security.Claims;

namespace LandaDoc.Shared.Security;

// A doctor's assistant (role "Assistant") signs in to the Doctor app with their own account and
// works on that one doctor's appointments, schedule and payments. Their access token carries the
// doctor's id in DoctorIdClaim; the endpoints open to assistants act on that doctor through
// DoctorIdOf. Everything else stays doctor-only.
// A doctor working at several establishments gives each its own assistants: the token then
// carries one ClinicIdClaim per establishment the assistant works at, and their hours and
// appointments are limited to those (ClinicIdsOf). No clinic claim = all of the doctor's places.
public static class DoctorAssistants
{
    public const string Role = "Assistant";
    public const string DoctorAndAssistant = "Doctor,Assistant";
    public const string DoctorIdClaim = "doctor_id";
    public const string ClinicIdClaim = "clinic_id";

    // The doctor the caller works for: themselves for a doctor, their doctor for an assistant
    public static Guid DoctorIdOf(ClaimsPrincipal user) =>
        Guid.Parse(user.IsInRole(Role)
            ? user.FindFirst(DoctorIdClaim)!.Value
            : user.FindFirst(ClaimTypes.NameIdentifier)!.Value);

    // The establishments an assistant is limited to; null for a doctor, or an assistant who
    // works at all of the doctor's establishments
    public static IReadOnlyList<Guid>? ClinicIdsOf(ClaimsPrincipal user)
    {
        if (!user.IsInRole(Role)) return null;
        var ids = user.FindAll(ClinicIdClaim)
            .Select(c => Guid.TryParse(c.Value, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).Distinct().ToList();
        return ids.Count == 0 ? null : ids;
    }

    // Whether someone limited to `clinics` may see or act on something at `clinicId`; things not
    // tied to an establishment (null) stay visible to all of the doctor's assistants
    public static bool CanSee(IReadOnlyList<Guid>? clinics, Guid? clinicId) =>
        clinics is null || clinicId is null || clinics.Contains(clinicId.Value);
}
