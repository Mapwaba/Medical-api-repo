using System.Security.Claims;
using LandaDoc.Payment.Data;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Controllers;

// Refunds after cancellations (made by CancellationRefunds). Patients and doctors see the refund
// for an appointment; admins see them all, send the ones FreshPay couldn't and mark them sent.
[ApiController]
[Route("api/refunds")]
public class RefundsController(PaymentDbContext db, CancellationRefunds refunds) : ControllerBase
{
    // The refund for an appointment: the patient, the family member who booked, or the doctor
    // (an assistant sees their doctor's)
    [HttpGet("by-appointment/{appointmentId:guid}")]
    [Authorize]
    public async Task<IActionResult> GetByAppointment(Guid appointmentId)
    {
        var refund = await db.Refunds.AsNoTracking().FirstOrDefaultAsync(r => r.AppointmentId == appointmentId);
        if (refund is null) return NotFound();

        var callerId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var doctorId = User.IsInRole(LandaDoc.Shared.Security.DoctorAssistants.Role)
            ? LandaDoc.Shared.Security.DoctorAssistants.DoctorIdOf(User) : callerId;
        if (refund.PatientId != callerId && refund.DoctorId != doctorId
            && !await db.Payments.AnyAsync(p => p.AppointmentId == appointmentId && p.BookedByUserId == callerId))
            return Forbid();
        return Ok(ToDto(refund));
    }

    // ── Admin ───────────────────────────────────────────────────────
    // Those to send by hand first, then the rest, newest first
    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetAll([FromQuery] RefundStatus? status)
    {
        var list = await db.Refunds.AsNoTracking()
            .Where(r => status == null || r.Status == status)
            .OrderByDescending(r => r.CreatedAt)
            .Take(500)
            .ToListAsync();
        return Ok(list.OrderBy(r => r.Status == RefundStatus.ToSendByHand ? 0 : r.Status == RefundStatus.Processing ? 1 : 2)
            .ThenByDescending(r => r.CreatedAt).Select(ToDto));
    }

    // FreshPay (or Stripe) refused earlier: try the automatic refund again
    [HttpPost("{id:guid}/retry")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Retry(Guid id, CancellationToken ct)
    {
        var refund = await db.Refunds.FindAsync([id], ct);
        if (refund is null) return NotFound();
        if (refund.Status != RefundStatus.ToSendByHand)
            return Conflict(new { error = "Only refunds waiting to be sent can be tried again" });
        await refunds.RetryAsync(refund, ct);
        return Ok(ToDto(refund));
    }

    // The admin sent it outside the app (Moko portal, Stripe dashboard…) and records it
    [HttpPost("{id:guid}/mark-sent")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> MarkSent(Guid id, [FromBody] MarkRefundSentRequest req, CancellationToken ct)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var refund = await db.Refunds.FindAsync([id], ct);
        if (refund is null) return NotFound();
        if (refund.Status == RefundStatus.Completed)
            return Conflict(new { error = "This refund was already sent" });
        await refunds.MarkSentByHandAsync(refund, Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!), req.Reference, req.Note, ct);
        return Ok(ToDto(refund));
    }

    private static RefundDto ToDto(Models.Refund r) => new(
        r.Id, r.AppointmentId, r.DoctorId, r.PatientId, r.Amount, r.PaidAmount, r.Percent, r.Provider, r.Status,
        r.PhoneNumber, r.Operator, r.PayerName, r.ProviderRef, r.Note, r.CreatedAt, r.CompletedAt);
}
