using System.Security.Claims;
using LandaDoc.Payment.Data;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using LandaDoc.Shared.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Controllers;

// Cash at the clinic (decided 2026-12-23): whether a doctor takes it, and the doctor recording the
// cash left to pay as received with the code the patient gives them
[ApiController]
[Route("api/cash")]
public class CashController(PaymentDbContext db, IAppointmentLookup appointments, IPublishEndpoint bus, ILogger<CashController> log) : ControllerBase
{
    // Shown on the patient's pay screen (and the public payment-link page asks through its own answer)
    [HttpGet("doctors/{doctorId:guid}")]
    [AllowAnonymous]
    public async Task<IActionResult> ForDoctor(Guid doctorId, CancellationToken ct) =>
        Ok(new CashOptionDto(await CashAtClinic.AcceptedByAsync(db, doctorId, ct), MobileMoneyFees.CashDepositPercent));

    // The calling doctor's choice (an assistant sees their doctor's)
    [HttpGet("doctor/me")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> Mine(CancellationToken ct) =>
        Ok(new CashOptionDto(await CashAtClinic.AcceptedByAsync(db, DoctorAssistants.DoctorIdOf(User), ct), MobileMoneyFees.CashDepositPercent));

    // Only the doctor switches it; bookings already paid with a deposit keep their cash
    [HttpPut("doctor/me")]
    [Authorize(Roles = "Doctor")]
    public async Task<IActionResult> SaveMine([FromBody] SaveCashOptionRequest request, CancellationToken ct)
    {
        var doctorId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var choice = await db.DoctorCashChoices.FindAsync([doctorId], ct);
        if (request.AcceptsCash)
        {
            if (choice is not null) db.DoctorCashChoices.Remove(choice);
        }
        else if (choice is null)
        {
            db.DoctorCashChoices.Add(new Models.DoctorCashChoice { DoctorId = doctorId, AcceptsCash = false });
        }
        await db.SaveChangesAsync(ct);
        log.LogInformation("Doctor {DoctorId} {Choice} cash at the clinic", doctorId, request.AcceptsCash ? "takes" : "no longer takes");
        return Ok(new CashOptionDto(request.AcceptsCash, MobileMoneyFees.CashDepositPercent));
    }

    // The doctor or assistant received the cash: the patient's code proves the patient agrees
    [HttpPost("appointments/{appointmentId:guid}/collected")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> Collected(Guid appointmentId, [FromBody] RecordCashRequest request, CancellationToken ct)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var doctorId = DoctorAssistants.DoctorIdOf(User);

        var rows = await db.Payments.Where(p => p.AppointmentId == appointmentId).OrderByDescending(p => p.CreatedAt).ToListAsync(ct);
        var deposit = rows.FirstOrDefault(p => p.Status == PaymentStatus.Completed && p.CashDue > 0);
        if (deposit is null || deposit.DoctorId != doctorId) return NotFound();
        // A refund after the deposit (cancelled more than 24 hours before, or by the doctor)
        if (rows[0].Status == PaymentStatus.Refunded)
            return Conflict(new { error = "This appointment was cancelled.", code = "cancelled" });
        if (await db.CashCollections.AnyAsync(c => c.AppointmentId == appointmentId, ct))
            return Conflict(new { error = "The cash for this appointment was already recorded.", code = "already_recorded" });

        // Cancelled less than 24 hours before leaves no refund row: ask Appointment
        var bearer = Request.Headers.Authorization.ToString();
        bearer = bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? bearer[7..].Trim() : bearer;
        try
        {
            if (await appointments.GetAsync(appointmentId, bearer, ct) is { Status: AppointmentStatus.Cancelled })
                return Conflict(new { error = "This appointment was cancelled.", code = "cancelled" });
        }
        catch (HttpRequestException ex)
        {
            log.LogWarning(ex, "Cash for appointment {AppointmentId}: Appointment service didn't answer; recorded without checking", appointmentId);
        }

        if (!CashAtClinic.Matches(deposit.CashCode, request.Code))
        {
            log.LogInformation("Wrong cash code typed for appointment {AppointmentId}", appointmentId);
            return BadRequest(new { error = "This code isn't the patient's. Ask the patient to read it from their appointment page.", code = "code_invalid" });
        }

        var collection = new Models.CashCollection
        {
            AppointmentId = appointmentId,
            DoctorId = deposit.DoctorId,
            PatientId = deposit.PatientId,
            Amount = deposit.CashDue!.Value,
            RecordedByUserId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        };
        db.CashCollections.Add(collection);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Conflict(new { error = "The cash for this appointment was already recorded.", code = "already_recorded" });
        }
        log.LogInformation("Cash {Amount} for appointment {AppointmentId} recorded as received by {UserId}",
            collection.Amount, appointmentId, collection.RecordedByUserId);
        // The patient side is told (and their open pages update); the cash is recorded either way
        try
        {
            await bus.Publish(new CashCollectedEvent(appointmentId, collection.DoctorId, collection.PatientId, collection.Amount, collection.CollectedAt), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Cash for appointment {AppointmentId} recorded, but the patient couldn't be told", appointmentId);
        }
        return Ok(new { collection.Amount, collection.CollectedAt });
    }
}
