using LandaDoc.Availability.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LandaDoc.Availability.Controllers;

// The "mine" endpoints are open to a doctor's assistants too: they keep the doctor's schedule —
// only at their own establishments when the doctor limited them to some (DoctorAssistants.ClinicIdsOf)
[ApiController]
[Route("api/[controller]")]
public class AvailabilityController(IAvailabilityService availability) : ControllerBase
{
    // clinicId: only the times the doctor works at that establishment (all of them without)
    [HttpGet("slots")]
    public async Task<IActionResult> GetSlots([FromQuery] Guid doctorId, [FromQuery] DateOnly date, [FromQuery] Guid? clinicId = null) =>
        Ok(await availability.GetSlotsWithZoneAsync(doctorId, date, clinicId));

    // Up to two months of days in one request (default a week), e.g. a calendar's free times
    [HttpGet("slots/range")]
    public async Task<IActionResult> GetSlotRange([FromQuery] Guid doctorId, [FromQuery] DateOnly from, [FromQuery] int days = 7,
        [FromQuery] Guid? clinicId = null)
    {
        if (days is < 1 or > 62) return BadRequest(new { error = "days must be between 1 and 62" });
        return Ok(await availability.GetSlotRangeAsync(doctorId, from, days, clinicId));
    }

    // The calling doctor's blocked slots over up to two months (default a week)
    [HttpGet("blocked/mine")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> GetMyBlocked([FromQuery] DateOnly from, [FromQuery] int days = 7)
    {
        if (days is < 1 or > 62) return BadRequest(new { error = "days must be between 1 and 62" });
        return Ok(await availability.GetBlockedAsync(DoctorId(), from, days));
    }

    // Take slots out of the schedule (time off, admin work); a booked slot stays booked
    [HttpPost("blocked/mine")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> BlockMine([FromBody] BlockSlotsRequest req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        if (!await WithinMyClinicsAsync(req.SlotStarts)) return NotYourClinic();
        return Ok(new { blocked = await availability.BlockAsync(DoctorId(), req.SlotStarts, req.Reason) });
    }

    // Give blocked slots back to patients
    [HttpPost("blocked/mine/unblock")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> UnblockMine([FromBody] BlockSlotsRequest req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        if (!await WithinMyClinicsAsync(req.SlotStarts)) return NotYourClinic();
        return Ok(new { unblocked = await availability.UnblockAsync(DoctorId(), req.SlotStarts) });
    }

    // The calling doctor, or the doctor an assistant works for
    private Guid DoctorId() => DoctorAssistants.DoctorIdOf(User);

    // An assistant limited to some establishments only blocks times worked there
    private async Task<bool> WithinMyClinicsAsync(IEnumerable<DateTime> slotStarts) =>
        DoctorAssistants.ClinicIdsOf(User) is not { } clinics
        || await availability.AllWithinClinicsAsync(DoctorId(), slotStarts, clinics);

    private ObjectResult NotYourClinic() =>
        StatusCode(403, new { error = "These hours are at an establishment you don't work at", code = "not_your_clinic" });

    [HttpGet("schedule/mine")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> GetMySchedule() =>
        Ok(await availability.GetScheduleAsync(DoctorId(), DoctorAssistants.ClinicIdsOf(User)));

    [HttpPut("schedule/mine")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> SetMySchedule([FromBody] UpdateScheduleRequest req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var doctorId = DoctorId();
        var clinics = DoctorAssistants.ClinicIdsOf(User);
        // The time zone comes from the browser: an assistant's may not be where the doctor works,
        // so their saves keep the doctor's zone
        var zone = User.IsInRole(DoctorAssistants.Role) ? null : req.TimeZone;
        var result = await availability.SetScheduleAsync(doctorId, req.Days, zone, clinics);
        return result.Status switch
        {
            ScheduleSaveStatus.EndsBeforeStart => BadRequest(new { error = "Hours must end after they start", code = "ends_before_start", day = result.Day?.ToString() }),
            // "day" and "clinicId" (the other place's hours, null for hours not tied to one) say which hours clash
            ScheduleSaveStatus.Overlap => BadRequest(new { error = "Hours overlap on the same day", code = "overlap", day = result.Day?.ToString(), clinicId = result.OtherClinicId }),
            ScheduleSaveStatus.NotYourClinic => NotYourClinic(),
            _ => Ok(await availability.GetScheduleAsync(doctorId, clinics)),
        };
    }
}
