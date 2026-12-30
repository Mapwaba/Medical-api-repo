using System.Security.Claims;
using System.Security.Cryptography;
using LandaDoc.Payment.Data;
using LandaDoc.Payment.Models;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.Contact;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Controllers;

// Someone else pays (decided 2026-11-27): the patient, or whoever booked, makes a link for an
// unpaid booking and sends it (WhatsApp, SMS…) to a relative, who pays on a public page of the
// Patient website without a LandaDoc account, by card or mobile money. The link works for
// PaymentLinks:HoldMinutes (24 hours, like an unpaid booking since 2026-12-02) from when it's
// made, never past the appointment, and keeps the booking that long. One link per booking; it
// stops working after that, once paid, or when the booking closes. A refund on cancellation goes back to whoever paid (their card or number), like any
// payment.
[ApiController]
[Route("api/payment-links")]
public class PaymentLinksController(
    PaymentDbContext db,
    IConfiguration cfg,
    IPublishEndpoint bus,
    IMakutaClient makuta,
    IAppointmentLookup appointments,
    ILogger<PaymentLinksController> log) : ControllerBase
{
    // Anyone holding a link can start payments: capped so it can't be used to flood phones
    public const int MaxAttempts = 10;

    private MakutaCheckout Checkout => new(db, cfg, bus, makuta, log);
    private int HoldMinutes => cfg.GetValue("PaymentLinks:HoldMinutes", 24 * 60);

    [HttpPost]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> Create([FromBody] CreatePaymentLinkRequest request, CancellationToken ct)
    {
        var row = await db.Payments.FirstOrDefaultAsync(p => p.Id == request.PaymentId, ct);
        if (row is null) return NotFound();
        var checkout = Checkout;
        var payment = await checkout.BookingRowAsync(row);
        var callerId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        if (payment.PatientId != callerId && payment.BookedByUserId != callerId) return Forbid();

        // Already made: the same link (it can't be made again to hold the booking longer)
        var existing = await db.PaymentLinks.FirstOrDefaultAsync(l => l.AppointmentId == payment.AppointmentId, ct);
        if (existing is not null)
            return existing.ExpiresAt > DateTime.UtcNow
                ? Ok(ToDto(existing))
                : Conflict(new { error = "The payment link for this booking has expired.", code = "link_expired" });

        if (await checkout.RefusalAsync(payment) is { } refusal) return refusal;

        // The place and time for the public page, from Appointment (with the caller's token)
        var bearer = Request.Headers.Authorization.ToString();
        bearer = bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? bearer[7..].Trim() : bearer;
        AppointmentDto? appt;
        try
        {
            appt = await appointments.GetAsync(payment.AppointmentId, bearer, ct);
        }
        catch (HttpRequestException ex)
        {
            log.LogWarning(ex, "Payment link for appointment {AppointmentId}: Appointment service didn't answer", payment.AppointmentId);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Please try again in a moment." });
        }
        if (appt is null) return NotFound();
        if (appt.Status != AppointmentStatus.Pending)
            return Conflict(new { error = "This booking can't be paid any more.", code = "not_payable" });

        var now = DateTime.UtcNow;
        // Slot times are on the doctor's clock: read on Booking:TimeZone (Kinshasa), as Appointment does
        var startsAt = LocalClock.ToUtc(appt.SlotStart, cfg["Booking:TimeZone"] ?? LocalClock.DefaultTimeZone);
        var expiresAt = now.AddMinutes(HoldMinutes);
        if (startsAt < expiresAt) expiresAt = startsAt;
        if (expiresAt <= now)
            return Conflict(new { error = "This booking can't be paid any more.", code = "not_payable" });
        var link = new PaymentLink
        {
            Token = NewToken(),
            PaymentId = payment.Id,
            AppointmentId = payment.AppointmentId,
            CreatedByUserId = callerId,
            DoctorId = payment.DoctorId,
            ClinicId = appt.ClinicId,
            PatientName = ShortName(request.PatientName),
            SlotStart = appt.SlotStart,
            CreatedAt = now,
            ExpiresAt = expiresAt,
        };
        db.PaymentLinks.Add(link);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Made at the same moment from another tab: that one stands
            db.ChangeTracker.Clear();
            var other = await db.PaymentLinks.FirstAsync(l => l.AppointmentId == payment.AppointmentId, ct);
            return Ok(ToDto(other));
        }

        // Appointment keeps the booking until then (never shortened, never past the slot)
        await bus.Publish(new PaymentStartedEvent(payment.AppointmentId, link.ExpiresAt, now), ct);
        log.LogInformation("Payment link made for appointment {AppointmentId} by {UserId}, valid until {ExpiresAt}",
            payment.AppointmentId, callerId, link.ExpiresAt);
        return Ok(ToDto(link));
    }

    // The booking's link, for the patient's page (204 when none was made)
    [HttpGet("by-appointment/{appointmentId:guid}")]
    [Authorize]
    public async Task<IActionResult> GetForAppointment(Guid appointmentId, CancellationToken ct)
    {
        var callerId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var mine = await db.Payments.AnyAsync(p => p.AppointmentId == appointmentId
            && (p.PatientId == callerId || p.BookedByUserId == callerId), ct);
        if (!mine) return NotFound();
        var link = await db.PaymentLinks.FirstOrDefaultAsync(l => l.AppointmentId == appointmentId, ct);
        return link is null ? NoContent() : Ok(ToDto(link));
    }

    // The public page: what is being paid, and whether it still can be
    [HttpGet("{token}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublic(string token, CancellationToken ct)
    {
        var link = await FindAsync(token, ct);
        if (link is null) return NotFound();
        var (state, latest) = await StateAsync(link, ct);
        var booking = await db.Payments.FirstAsync(p => p.Id == link.PaymentId, ct);
        return Ok(new PublicPaymentLinkDto(state, link.DoctorId, link.ClinicId, link.PatientName,
            link.SlotStart, booking.GrossAmount, link.ExpiresAt, latest.Status, latest.CreatedAt,
            await CashAtClinic.AcceptedByAsync(db, link.DoctorId, ct)));
    }

    // Someone pays through the link: mobile money (Congolese number) or card (any number + email)
    [HttpPost("{token}/pay")]
    [AllowAnonymous]
    public async Task<IActionResult> Pay(string token, [FromBody] PayByLinkRequest request, CancellationToken ct)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var link = await FindAsync(token, ct);
        if (link is null) return NotFound();

        var (state, _) = await StateAsync(link, ct);
        if (state != PaymentLinkState.Payable)
            return Conflict(new { error = "This payment link can't be used any more.", code = $"link_{state.ToString().ToLowerInvariant()}" });
        if (link.Attempts >= MaxAttempts)
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many payment attempts with this link. Ask for a new booking.", code = "too_many_attempts" });

        var checkout = Checkout;
        var payment = await db.Payments.FirstAsync(p => p.Id == link.PaymentId, ct);
        if (await checkout.RefusalAsync(payment) is { } refusal) return refusal;

        string? email = null;
        if (request.Provider == PaymentProvider.MakutaCard)
        {
            email = request.Email?.Trim();
            if (!EmailAddresses.IsValid(email))
                return BadRequest(new { error = "Enter a valid email address to pay by card", code = "email_invalid" });
        }
        else if (request.Provider != PaymentProvider.Makuta)
            return BadRequest(new { error = "Pay by card or mobile money" });
        // Cash at the clinic: the payer pays only the deposit, the patient brings the rest
        if (request.CashAtClinic && !await CashAtClinic.AcceptedByAsync(db, payment.DoctorId, ct))
            return BadRequest(new { error = "This doctor doesn't take cash at the clinic", code = "cash_not_accepted" });

        // No account, so no country: a number typed without its + code is read as Congolese
        var result = request.Provider == PaymentProvider.MakutaCard
            ? await checkout.CardAsync(payment, request.PhoneNumber, request.PayerName, null, email!, request.CashAtClinic)
            : await checkout.MobileMoneyAsync(payment, request.PhoneNumber, request.Operator, request.PayerName, request.CashAtClinic);

        // Only payments Makuta started count towards the cap (a mistyped number doesn't)
        if (result is OkObjectResult)
        {
            link.Attempts++;
            await db.SaveChangesAsync(ct);
            log.LogInformation("Payment link for appointment {AppointmentId} used to pay by {Provider} (attempt {Attempt})",
                link.AppointmentId, request.Provider, link.Attempts);
        }
        return result;
    }

    private Task<PaymentLink?> FindAsync(string token, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(token) || token.Length > 64
            ? Task.FromResult<PaymentLink?>(null)
            : db.PaymentLinks.FirstOrDefaultAsync(l => l.Token == token, ct);

    // Where the link stands, from the booking's latest ledger row (and any claim under review)
    private async Task<(PaymentLinkState State, Models.Payment Latest)> StateAsync(PaymentLink link, CancellationToken ct)
    {
        var latest = await db.Payments
            .Where(p => p.AppointmentId == link.AppointmentId)
            .OrderByDescending(p => p.CreatedAt)
            .FirstAsync(ct);
        if (latest.Status == PaymentStatus.Completed) return (PaymentLinkState.Paid, latest);
        if (latest.Status == PaymentStatus.Refunded
            || latest.ProviderRef == CancellationRefunds.CancelledRef(link.AppointmentId))
            return (PaymentLinkState.Closed, latest);
        if (await db.InsuranceClaims.AnyAsync(c => c.AppointmentId == link.AppointmentId
                && (c.Status == InsuranceClaimStatus.Submitted || c.Status == InsuranceClaimStatus.Approved || c.Status == InsuranceClaimStatus.Settled), ct))
            return (PaymentLinkState.Closed, latest);
        if (link.ExpiresAt <= DateTime.UtcNow) return (PaymentLinkState.Expired, latest);
        return (PaymentLinkState.Payable, latest);
    }

    private PaymentLinkDto ToDto(PaymentLink link) =>
        new(link.Token, $"{(cfg["Frontend:PatientBaseUrl"] ?? "").TrimEnd('/')}/pay/{link.Token}",
            link.AppointmentId, link.CreatedAt, link.ExpiresAt);

    // 32 random bytes, URL-safe base64 (43 characters)
    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // "Ruth Mbuyi Ilunga" → "Ruth M.": enough for the relative to recognise, not a full name on a
    // page anyone with the link can open
    public static string? ShortName(string? name)
    {
        var parts = (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => null,
            1 => Trim(parts[0], 60),
            _ => $"{Trim(parts[0], 60)} {char.ToUpperInvariant(parts[1][0])}.",
        };
    }

    private static string? Trim(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length > max ? t[..max] : s.Trim();
}
