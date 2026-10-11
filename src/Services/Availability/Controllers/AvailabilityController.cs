using LandaDoc.Availability.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LandaDoc.Availability.Controllers;

// The "mine" endpoints are open to a doctor's assistants too: they keep the doctor's schedule
[ApiController]
[Route("api/[controller]")]
public class AvailabilityController(IAvailabilityService availability) : ControllerBase
{
    [HttpGet("slots")]
    public async Task<IActionResult> GetSlots([FromQuery] Guid doctorId, [FromQuery] DateOnly date) =>
        Ok(await availability.GetSlotsWithZoneAsync(doctorId, date));

    // Up to two months of days in one request (default a week), e.g. a calendar's free times
    [HttpGet("slots/range")]
    public async Task<IActionResult> GetSlotRange([FromQuery] Guid doctorId, [FromQuery] DateOnly from, [FromQuery] int days = 7)
    {
        if (days is < 1 or > 62) return BadRequest(new { error = "days must be between 1 and 62" });
        return Ok(await availability.GetSlotRangeAsync(doctorId, from, days));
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
        return Ok(new { blocked = await availability.BlockAsync(DoctorId(), req.SlotStarts, req.Reason) });
    }

    // Give blocked slots back to patients
    [HttpPost("blocked/mine/unblock")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> UnblockMine([FromBody] BlockSlotsRequest req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        return Ok(new { unblocked = await availability.UnblockAsync(DoctorId(), req.SlotStarts) });
    }

    // The calling doctor, or the doctor an assistant works for
    private Guid DoctorId() => DoctorAssistants.DoctorIdOf(User);

    [HttpGet("schedule/mine")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> GetMySchedule()
    {
        var doctorId = DoctorId();
        return Ok(await availability.GetScheduleAsync(doctorId));
    }

    [HttpPut("schedule/mine")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> SetMySchedule([FromBody] UpdateScheduleRequest req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var doctorId = DoctorId();
        // The time zone comes from the browser: an assistant's may not be where the doctor works,
        // so their saves keep the doctor's zone
        var zone = User.IsInRole(DoctorAssistants.Role) ? null : req.TimeZone;
        await availability.SetScheduleAsync(doctorId, req.Days, zone);
        return Ok(await availability.GetScheduleAsync(doctorId));
    }
}
