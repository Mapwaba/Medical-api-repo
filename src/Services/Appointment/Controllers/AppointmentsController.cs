using System.Security.Claims;
using LandaDoc.Appointment.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LandaDoc.Appointment.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AppointmentsController(IAppointmentService appointments, ILogger<AppointmentsController> log) : ControllerBase
{
    [HttpPost]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> Create([FromBody] CreateAppointmentRequest req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var callerId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        var result = await appointments.CreateAsync(callerId, req);
        if (result.Status == CreateAppointmentResultStatus.Success)
        {
            var a = result.Appointment!;
            log.LogInformation("Appointment {AppointmentId} (ref {RefNumber}) booked by {UserId} for patient {PatientId} with doctor {DoctorId} at {SlotStart}",
                a.Id, a.RefNumber, callerId, a.PatientId, a.DoctorId, a.SlotStart);
        }
        else
        {
            log.LogInformation("Booking by {UserId} with doctor {DoctorId} at {SlotStart} refused: {Reason}",
                callerId, req.DoctorId, req.SlotStart, result.Status);
        }
        return result.Status switch
        {
            CreateAppointmentResultStatus.Forbidden => Forbid(),
            CreateAppointmentResultStatus.SlotConflict => Conflict(new { error = "Slot no longer available" }),
            // 409 like a taken slot, so the apps reload the times and the started one disappears
            CreateAppointmentResultStatus.SlotInPast => Conflict(new { error = "That time has already passed", code = "slot_past" }),
            CreateAppointmentResultStatus.Success => StatusCode(201, result.Appointment),
            _ => Problem()
        };
    }

    // A doctor's assistant gets their doctor's appointments — at their own establishments only,
    // when the doctor limited them to some (appointments not tied to one stay visible)
    [HttpGet("mine")]
    [Authorize]
    public async Task<IActionResult> GetMine()
    {
        var mine = User.IsInRole(DoctorAssistants.Role)
            ? await appointments.GetMineAsync(DoctorAssistants.DoctorIdOf(User), "Doctor")
            : await appointments.GetMineAsync(Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!), User.FindFirstValue(ClaimTypes.Role)!);
        var clinics = DoctorAssistants.ClinicIdsOf(User);
        return Ok(mine.Where(a => DoctorAssistants.CanSee(clinics, a.ClinicId)).Select(MapToDto));
    }

    // Admin reports: every appointment whose slot falls in [from, to) (dates in the clinics' clock,
    // like the slots), newest first
    [HttpGet("admin")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetAll([FromQuery] DateTime? from, [FromQuery] DateTime? to) =>
        Ok((await appointments.GetAllAsync(from, to)).Select(MapToDto));

    [HttpGet("stats/by-doctor")]
    public async Task<IActionResult> StatsByDoctor() => Ok(await appointments.GetStatsByDoctorAsync());

    [HttpGet("{id:guid}")]
    [Authorize]
    public async Task<IActionResult> GetById(Guid id)
    {
        var appt = await appointments.GetByIdAsync(id);
        if (appt is null) return NotFound();

        // Only the people involved: the patient, their doctor (or the doctor's assistant), or the
        // family member who booked it
        var callerId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var assistantsDoctor = User.IsInRole(DoctorAssistants.Role) ? DoctorAssistants.DoctorIdOf(User) : (Guid?)null;
        if (callerId != appt.PatientId && callerId != appt.DoctorId && callerId != appt.BookedByUserId
            && !(assistantsDoctor == appt.DoctorId && DoctorAssistants.CanSee(DoctorAssistants.ClinicIdsOf(User), appt.ClinicId)))
            return Forbid();

        return Ok(MapToDto(appt));
    }

    [HttpPatch("{id:guid}/complete")]
    [Authorize(Roles = "Doctor")]
    public async Task<IActionResult> Complete(Guid id)
    {
        var doctorId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var result = await appointments.CompleteAsync(id, doctorId);
        if (result.Status == CompleteAppointmentResultStatus.Success)
            log.LogInformation("Appointment {AppointmentId} marked completed by doctor {DoctorId}", id, doctorId);
        return result.Status switch
        {
            CompleteAppointmentResultStatus.NotFound => NotFound(),
            CompleteAppointmentResultStatus.Forbidden => Forbid(),
            CompleteAppointmentResultStatus.InvalidStatus => Conflict(new { error = "Appointment cannot be completed from its current status" }),
            CompleteAppointmentResultStatus.Success => Ok(MapToDto(result.Appointment!)),
            _ => Problem()
        };
    }

    // The patient didn't come (doctor, or their assistant at the desk)
    [HttpPatch("{id:guid}/no-show")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> NoShow(Guid id)
    {
        var doctorId = DoctorAssistants.DoctorIdOf(User);
        var clinics = User.IsInRole(DoctorAssistants.Role) ? DoctorAssistants.ClinicIdsOf(User) : null;
        var result = await appointments.MarkNoShowAsync(id, doctorId, clinics);
        if (result.Status == NoShowResultStatus.Success)
            log.LogInformation("Appointment {AppointmentId} marked as no-show by {UserId}", id, User.FindFirstValue(ClaimTypes.NameIdentifier));
        return result.Status switch
        {
            NoShowResultStatus.NotFound => NotFound(),
            NoShowResultStatus.Forbidden => Forbid(),
            NoShowResultStatus.InvalidStatus => Conflict(new { error = "Only a confirmed appointment can be marked as missed", code = "not_confirmed" }),
            NoShowResultStatus.TooEarly => Conflict(new { error = "The appointment hasn't started yet", code = "too_early" }),
            NoShowResultStatus.Success => Ok(MapToDto(result.Appointment!)),
            _ => Problem()
        };
    }

    [HttpPatch("{id:guid}/reschedule")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> Reschedule(Guid id, [FromBody] RescheduleRequest req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var patientId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var result = await appointments.RescheduleAsync(id, patientId, req);
        if (result.Status == RescheduleAppointmentResultStatus.Success)
            log.LogInformation("Appointment {AppointmentId} rescheduled by {UserId} to {SlotStart}", id, patientId, req.SlotStart);
        else
            log.LogInformation("Reschedule of appointment {AppointmentId} by {UserId} to {SlotStart} refused: {Reason}",
                id, patientId, req.SlotStart, result.Status);
        return result.Status switch
        {
            RescheduleAppointmentResultStatus.NotFound => NotFound(),
            RescheduleAppointmentResultStatus.Forbidden => Forbid(),
            RescheduleAppointmentResultStatus.InvalidStatus => Conflict(new { error = "Appointment cannot be rescheduled from its current status" }),
            RescheduleAppointmentResultStatus.SlotConflict => Conflict(new { error = "That slot is no longer available" }),
            RescheduleAppointmentResultStatus.SlotInPast => Conflict(new { error = "That time has already passed", code = "slot_past" }),
            RescheduleAppointmentResultStatus.Success => Ok(MapToDto(result.Appointment!)),
            _ => Problem()
        };
    }

    // What cancelling now would mean (refund share, or why it can't be cancelled), shown before
    // the patient or doctor confirms. Assistants can't cancel (doctor only).
    [HttpGet("{id:guid}/cancellation")]
    [Authorize(Roles = "Patient,Doctor")]
    public async Task<IActionResult> PreviewCancellation(Guid id)
    {
        var preview = await appointments.PreviewCancellationAsync(id, CallerId(), User.IsInRole("Doctor"));
        return preview is null ? NotFound() : Ok(preview);
    }

    [HttpPost("{id:guid}/cancel")]
    [Authorize(Roles = "Patient,Doctor")]
    public async Task<IActionResult> Cancel(Guid id, [FromBody] CancelAppointmentRequest? req)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var callerId = CallerId();
        var result = await appointments.CancelAsync(id, callerId, User.IsInRole("Doctor"), req?.Reason);
        if (result.Status == CancelAppointmentResultStatus.Success)
        {
            var a = result.Appointment!;
            // The reason is free text, so it stays out of the logs (it's on the appointment)
            log.LogInformation("Appointment {AppointmentId} cancelled by {CancelledBy} {UserId} ({SlotStart}); refund {RefundPercent}% of what was paid",
                a.Id, a.CancelledBy, callerId, a.SlotStart, a.RefundPercent ?? 0);
        }
        else
        {
            log.LogInformation("Cancellation of appointment {AppointmentId} by {UserId} refused: {Reason}", id, callerId, result.Status);
        }
        return result.Status switch
        {
            CancelAppointmentResultStatus.NotFound => NotFound(),
            CancelAppointmentResultStatus.Forbidden => Forbid(),
            CancelAppointmentResultStatus.InvalidStatus => Conflict(new { error = "This appointment can no longer be cancelled", code = "invalid_status" }),
            CancelAppointmentResultStatus.TooLate => Conflict(new { error = "The appointment has already started", code = "too_late" }),
            CancelAppointmentResultStatus.Success => Ok(MapToDto(result.Appointment!)),
            _ => Problem()
        };
    }

    private Guid CallerId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static AppointmentDto MapToDto(Models.Appointment a) => new(
        a.Id, a.RefNumber, a.DoctorId, a.PatientId, a.ClinicId, a.SlotStart, a.SlotEnd,
        a.Motif, a.Status, a.Notes, null, null, null, null, a.CreatedAt,
        a.AwaitingInsuranceReview ? a.InsuranceReviewDueAt : null,
        a.BookedByUserId == a.PatientId || a.BookedByUserId == Guid.Empty ? null : a.BookedByUserId,
        a.CancelledBy, a.CancelledAt, a.CancellationReason, a.RefundPercent);
}
