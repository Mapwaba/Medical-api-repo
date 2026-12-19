using System.Security.Claims;
using LandaDoc.Payment.Data;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using LandaDoc.Shared.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Controllers;

// Insurance claims are filed by the patient through POST /api/payments/{id}/initiate
// (Provider = Insurance). From there the doctor reviews them (approve / decline) and later
// reconciles them with the insurer (settled / rejected).
[ApiController]
[Route("api/insurance-claims")]
public class InsuranceClaimsController(PaymentDbContext db, IPublishEndpoint bus, ILogger<InsuranceClaimsController> log) : ControllerBase
{
    // Every claim on the calling doctor's appointments, newest first (an assistant sees their
    // doctor's, but only the doctor answers them)
    [HttpGet("doctor/me")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> GetMineAsDoctor()
    {
        var callerId = DoctorAssistants.DoctorIdOf(User);
        var claims = await db.InsuranceClaims
            .Where(c => c.DoctorId == callerId)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();
        return Ok(claims.Select(MapToDto));
    }

    // The numbers next to the menus (see InsuranceClaimCountsDto): the doctor's claims to review
    // and awaiting the insurer, or the patient's claims waiting for the doctor's answer
    [HttpGet("counts")]
    [Authorize]
    public async Task<IActionResult> GetCounts()
    {
        if (User.IsInRole("Doctor") || User.IsInRole(DoctorAssistants.Role))
        {
            var doctorId = DoctorAssistants.DoctorIdOf(User);
            var mine = db.InsuranceClaims.Where(c => c.DoctorId == doctorId);
            return Ok(new InsuranceClaimCountsDto(
                await mine.CountAsync(c => c.Status == InsuranceClaimStatus.Submitted),
                await mine.CountAsync(c => c.Status == InsuranceClaimStatus.Approved),
                0));
        }

        var callerId = CallerId();
        var bookedForOthers = db.Payments.Where(p => p.BookedByUserId == callerId).Select(p => p.AppointmentId);
        var waiting = await db.InsuranceClaims.CountAsync(c => c.Status == InsuranceClaimStatus.Submitted
            && (c.PatientId == callerId || bookedForOthers.Contains(c.AppointmentId)));
        return Ok(new InsuranceClaimCountsDto(0, 0, waiting));
    }

    // The latest claim for an appointment (a declined claim can be followed by a new one)
    [HttpGet("by-appointment/{appointmentId:guid}")]
    [Authorize]
    public async Task<IActionResult> GetByAppointment(Guid appointmentId)
    {
        var claim = await db.InsuranceClaims
            .Where(c => c.AppointmentId == appointmentId)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync();
        if (claim is null) return NotFound();

        // The patient, their doctor, or the family member who booked (and filed the claim) for them
        var callerId = CallerId();
        if (claim.PatientId != callerId && claim.DoctorId != callerId
            && !await db.Payments.AnyAsync(p => p.AppointmentId == appointmentId && p.BookedByUserId == callerId))
            return Forbid();

        return Ok(MapToDto(claim));
    }

    // The doctor accepts the patient's cover: the booking counts as paid (insurer pays later).
    // The app can't check the cover itself, so the doctor confirms it with the insurer first and
    // records what the insurer gave them (authorisation number, or the agent's name) as Note.
    [HttpPost("{id:guid}/approve")]
    [Authorize(Roles = "Doctor")]
    public async Task<IActionResult> Approve(Guid id, [FromBody] ClaimActionRequest req)
    {
        var reference = Clean(req.Note);
        if (reference is null)
            return BadRequest(new { error = "Enter the reference the insurer gave you when you checked the cover" });

        var claim = await db.InsuranceClaims.FindAsync(id);
        if (claim is null) return NotFound();
        if (claim.DoctorId != CallerId()) return Forbid();
        if (claim.Status != InsuranceClaimStatus.Submitted)
            return Conflict(new { error = "Only submitted claims can be approved" });

        // The booking must still be waiting for payment (not expired, not paid another way)
        var latest = await db.Payments
            .Where(p => p.AppointmentId == claim.AppointmentId)
            .OrderByDescending(p => p.CreatedAt)
            .FirstAsync();
        if (!Services.CancellationRefunds.AwaitingPayment(latest))
            return Conflict(new { error = "This booking is no longer waiting for payment" });

        claim.Status = InsuranceClaimStatus.Approved;
        claim.AuthorizationReference = reference;
        claim.UpdatedAt = DateTime.UtcNow;

        // The ledger row is what tells the rest of the system "this booking is paid for".
        // ProviderRef ties it back to the claim (the doctor's Payments page uses that link).

        // Insert a new Completed row (immutable ledger — no updates)
        db.Payments.Add(new Models.Payment
        {
            AppointmentId = latest.AppointmentId,
            DoctorId = latest.DoctorId,
            PatientId = latest.PatientId,
            GrossAmount = latest.GrossAmount,
            PlatformFee = latest.PlatformFee,
            NetAmount = latest.NetAmount,
            Status = PaymentStatus.Completed,
            Provider = PaymentProvider.Insurance,
            ProviderRef = $"claim_{claim.Id:N}",
        });
        await db.SaveChangesAsync();

        // Appointment confirms the booking; Notification tells the patient their cover was accepted
        await bus.Publish(new PaymentCompletedEvent(
            claim.AppointmentId, claim.DoctorId, claim.PatientId, DateTime.UtcNow, PaymentProvider.Insurance));
        log.LogInformation("Insurance claim {ClaimId} approved by doctor {DoctorId}; appointment {AppointmentId} counts as paid ({Amount} owed by insurer {InsurerId})",
            claim.Id, claim.DoctorId, claim.AppointmentId, claim.Amount, claim.InsurerId);
        return Ok(MapToDto(claim));
    }

    // The doctor won't take this cover: the patient can pay another way
    [HttpPost("{id:guid}/decline")]
    [Authorize(Roles = "Doctor")]
    public async Task<IActionResult> Decline(Guid id, [FromBody] ClaimActionRequest req)
    {
        var claim = await db.InsuranceClaims.FindAsync(id);
        if (claim is null) return NotFound();
        if (claim.DoctorId != CallerId()) return Forbid();
        if (claim.Status != InsuranceClaimStatus.Submitted)
            return Conflict(new { error = "Only submitted claims can be declined" });

        claim.Status = InsuranceClaimStatus.Declined;
        claim.Note = Clean(req.Note);
        claim.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        // Appointment gives the patient time to pay another way; Notification tells them why
        await bus.Publish(new InsuranceClaimDeclinedEvent(
            claim.AppointmentId, claim.DoctorId, claim.PatientId, claim.Note, DateTime.UtcNow));
        // The reason is free text the doctor typed, so it stays out of the logs (it's on the claim)
        log.LogInformation("Insurance claim {ClaimId} declined by doctor {DoctorId}; appointment {AppointmentId} must be paid another way",
            claim.Id, claim.DoctorId, claim.AppointmentId);
        return Ok(MapToDto(claim));
    }

    // Reconciliation: the insurer paid the claim
    [HttpPost("{id:guid}/settle")]
    [Authorize(Roles = "Doctor")]
    public Task<IActionResult> Settle(Guid id, [FromBody] ClaimActionRequest req) =>
        ReconcileAsync(id, InsuranceClaimStatus.Settled, req);

    // Reconciliation: the insurer refused to pay. The booking stays confirmed, and the patient
    // is told they now owe the doctor the amount directly.
    [HttpPost("{id:guid}/reject")]
    [Authorize(Roles = "Doctor")]
    public async Task<IActionResult> Reject(Guid id, [FromBody] ClaimActionRequest req)
    {
        var result = await ReconcileAsync(id, InsuranceClaimStatus.Rejected, req);
        if (result is OkObjectResult { Value: InsuranceClaimDto claim })
        {
            await bus.Publish(new InsuranceClaimRejectedEvent(
                claim.AppointmentId, claim.DoctorId, claim.PatientId, claim.InsurerName, claim.Amount, claim.Note, DateTime.UtcNow));
        }
        return result;
    }

    // Shared by settle and reject: only an approved claim can be closed, and the note is stored
    // as the insurer's reference (settled) or as the reason (rejected). The patient's booking
    // doesn't change either way.
    private async Task<IActionResult> ReconcileAsync(Guid id, InsuranceClaimStatus outcome, ClaimActionRequest req)
    {
        var claim = await db.InsuranceClaims.FindAsync(id);
        if (claim is null) return NotFound();
        if (claim.DoctorId != CallerId()) return Forbid();
        if (claim.Status != InsuranceClaimStatus.Approved)
            return Conflict(new { error = "Only approved claims can be reconciled" });

        claim.Status = outcome;
        if (outcome == InsuranceClaimStatus.Settled) claim.InsurerReference = Clean(req.Note);
        else claim.Note = Clean(req.Note);
        claim.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        log.LogInformation("Insurance claim {ClaimId} marked {Outcome} by doctor {DoctorId} (appointment {AppointmentId}, {Amount}, insurer {InsurerId})",
            claim.Id, outcome, claim.DoctorId, claim.AppointmentId, claim.Amount, claim.InsurerId);
        return Ok(MapToDto(claim));
    }

    private Guid CallerId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static InsuranceClaimDto MapToDto(Models.InsuranceClaim c) => new(
        c.Id, c.PaymentId, c.AppointmentId, c.DoctorId, c.PatientId,
        c.InsurerId, c.InsurerName, c.MemberNumber, c.MemberName,
        c.Amount, c.Status, c.Note, c.InsurerReference, c.CreatedAt, c.UpdatedAt, c.AuthorizationReference);
}
