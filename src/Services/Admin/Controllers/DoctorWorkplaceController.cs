using System.Security.Claims;
using LandaDoc.Admin.Data;
using LandaDoc.Admin.Services;
using LandaDoc.Shared.Contact;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Models;
using LandaDoc.Shared.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Admin.Controllers;

// The establishments a doctor works at, editable by that doctor from the Doctor app's
// Workplace page. A doctor can only see and change clinics linked to their own profile.
// Their assistants can read them (only their own establishments, when limited to some) to
// name the places on the schedule and the agenda.
[ApiController]
[Route("api/doctors/me/workplaces")]
[Authorize]
public class DoctorWorkplaceController(AdminDbContext db, IClinicService clinics) : ControllerBase
{
    [HttpGet]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> GetMine()
    {
        var profile = await MyProfileAsync();
        if (profile is null) return NotFound();
        var limitedTo = DoctorAssistants.ClinicIdsOf(User);
        return Ok(profile.Clinics
            .Where(c => limitedTo is null || limitedTo.Contains(c.Id))
            .OrderBy(c => c.Name).Select(MapToDto));
    }

    [HttpPut("{clinicId:guid}")]
    [Authorize(Roles = "Doctor")]
    public async Task<IActionResult> Update(Guid clinicId, [FromBody] UpdateWorkplaceRequest req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        if (req.LogoDataUrl is not null && !req.LogoDataUrl.StartsWith("data:image/", StringComparison.Ordinal))
            return ValidationProblem(new ValidationProblemDetails(new Dictionary<string, string[]>
            {
                [nameof(req.LogoDataUrl)] = ["The logo must be an image."]
            }));

        var profile = await MyProfileAsync();
        var clinic = profile?.Clinics.FirstOrDefault(c => c.Id == clinicId);
        if (clinic is null) return NotFound();
        // A doctor waiting for approval (or suspended) can't change a clinic that others rely on
        if (profile!.Status != DoctorApprovalStatus.Approved) return NotApproved();
        if (!PhoneNumbers.TryAccept(req.Phone, clinic.Phone, out var phone)) return BadRequest(ClinicsController.PhoneError());
        if (!ClinicsController.LocationAccepted(req.Latitude, req.Longitude)) return BadRequest(ClinicsController.LocationError());

        clinic.Address = Blank(req.Address);
        clinic.Phone = phone;
        clinic.Email = Blank(req.Email);
        clinic.Website = Blank(req.Website);
        clinic.Description = Blank(req.Description);
        clinic.LogoDataUrl = Blank(req.LogoDataUrl);
        clinic.Latitude = req.Latitude;
        clinic.Longitude = req.Longitude;

        // Goes through the clinic service (same tracked entity) so name/city/address changes are
        // saved together with the fields above and published to Search like an admin edit.
        var updated = await clinics.UpdateAsync(clinic.Id, new UpdateClinicRequest(
            req.Name.Trim(), null, clinic.Address, req.City.Trim(), clinic.Phone));
        return Ok(MapToDto(updated!));
    }

    private async Task<Models.DoctorProfile?> MyProfileAsync()
    {
        // The doctor themselves, or the doctor an assistant works for
        var userId = DoctorAssistants.DoctorIdOf(User);
        return await db.DoctorProfiles.Include(d => d.Clinics).FirstOrDefaultAsync(d => d.UserId == userId);
    }

    private ObjectResult NotApproved() =>
        Problem("Your account must be approved by an administrator first.", statusCode: StatusCodes.Status403Forbidden);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static WorkplaceDto MapToDto(Models.Clinic c) =>
        new(c.Id, c.Name, c.Type, c.Address, c.City, c.Phone, c.Email, c.Website, c.Description, c.LogoDataUrl, c.Latitude, c.Longitude);
}
