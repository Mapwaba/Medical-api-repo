using System.Security.Claims;
using System.Text.Json;
using LandaDoc.Payment.Data;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.Contact;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using LandaDoc.Shared.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Stripe;
using Stripe.Checkout;
using StripeEvent = Stripe.Event;

namespace LandaDoc.Payment.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PaymentsController(
    PaymentDbContext db,
    IConfiguration cfg,
    IPublishEndpoint bus,
    IMakutaClient makuta,
    CancellationRefunds refunds,
    ILogger<PaymentsController> log) : ControllerBase
{
    // Stripe calls this endpoint when payment succeeds or fails
    [HttpPost("webhook/stripe")]
    [AllowAnonymous]
    public async Task<IActionResult> StripeWebhook()
    {
        var json = await new StreamReader(Request.Body).ReadToEndAsync();
        var signature = Request.Headers["Stripe-Signature"];
        var secret = cfg["Stripe:WebhookSecret"]!;
        StripeEvent stripeEvent;
        try
        {
            stripeEvent = EventUtility.ConstructEvent(json, signature, secret);
        }
        catch (StripeException)
        {
            log.LogWarning("Stripe webhook rejected: invalid signature");
            return BadRequest();
        }

        if (stripeEvent.Type == Events.PaymentIntentSucceeded)
        {
            var intent = (PaymentIntent)stripeEvent.Data.Object;
            var paymentId = Guid.Parse(intent.Metadata["payment_id"]);
            var payment = await db.Payments.FindAsync(paymentId);
            if (payment is null) return Ok();

            // Stripe retries webhook delivery — guard the insert-only ledger against duplicates
            var alreadyCompleted = await db.Payments
                .AnyAsync(p => p.ProviderRef == intent.Id);
            if (alreadyCompleted) return Ok();

            // Insert a new Completed row (immutable ledger — no updates)
            var completed = new Models.Payment
            {
                AppointmentId = payment.AppointmentId,
                DoctorId = payment.DoctorId,
                PatientId = payment.PatientId,
                BookedByUserId = payment.BookedByUserId,
                GrossAmount = payment.GrossAmount,
                PlatformFee = payment.PlatformFee,
                NetAmount = payment.NetAmount,
                Status = PaymentStatus.Completed,
                Provider = PaymentProvider.Stripe,
                ProviderRef = intent.Id,
            };
            db.Payments.Add(completed);
            await db.SaveChangesAsync();

            // Paid after the appointment was cancelled: refunded in full, nothing confirmed
            if (await refunds.RefundIfCancelledAsync(completed))
                return Ok();

            await bus.Publish(new PaymentCompletedEvent(
                payment.AppointmentId, payment.DoctorId,
                payment.PatientId, DateTime.UtcNow));
            log.LogInformation("Card payment succeeded for appointment {AppointmentId}: {Amount} (Stripe {ProviderRef})",
                payment.AppointmentId, payment.GrossAmount, intent.Id);
        }
        else if (stripeEvent.Type == Events.PaymentIntentPaymentFailed)
        {
            var intent = (PaymentIntent)stripeEvent.Data.Object;
            var paymentId = Guid.Parse(intent.Metadata["payment_id"]);
            var payment = await db.Payments.FindAsync(paymentId);
            if (payment is null) return Ok();

            // Stripe retries webhook delivery — guard the insert-only ledger against duplicates
            var alreadyFailed = await db.Payments
                .AnyAsync(p => p.ProviderRef == intent.Id);
            if (alreadyFailed) return Ok();

            var reason = intent.LastPaymentError?.Message;

            // Insert a new Failed row (immutable ledger — no updates)
            db.Payments.Add(new Models.Payment
            {
                AppointmentId = payment.AppointmentId,
                DoctorId = payment.DoctorId,
                PatientId = payment.PatientId,
                GrossAmount = payment.GrossAmount,
                PlatformFee = payment.PlatformFee,
                NetAmount = payment.NetAmount,
                Status = PaymentStatus.Failed,
                Provider = PaymentProvider.Stripe,
                ProviderRef = intent.Id,
            });
            await db.SaveChangesAsync();
            await bus.Publish(new PaymentFailedEvent(
                payment.AppointmentId, reason, DateTime.UtcNow));
            log.LogWarning("Card payment failed for appointment {AppointmentId} (Stripe {ProviderRef}): {Reason}",
                payment.AppointmentId, intent.Id, reason);
        }
        return Ok();
    }

    // Makuta calls this endpoint (the callback URL given to Makuta at onboarding) once a mobile
    // money transaction is processed: {"scope","status","message","txnId","callbackReference"}.
    // The callback isn't signed, so anyone could post one: only txnId is taken from it, and the
    // outcome recorded is the one Makuta's retrieve endpoint returns for that transaction.
    // Makuta may send the same callback several times; the ledger records it once. Callbacks that
    // never arrive are caught by MobileMoneyReconciliationService.
    [HttpPost("webhook/makuta")]
    [AllowAnonymous]
    public async Task<IActionResult> MakutaWebhook([FromServices] MobileMoneySettlement settlement, CancellationToken ct)
    {
        var json = await new StreamReader(Request.Body).ReadToEndAsync(ct);

        JsonElement root;
        try
        {
            root = JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch (JsonException)
        {
            return BadRequest();
        }
        if (root.ValueKind != JsonValueKind.Object) return BadRequest();

        var callback = MakutaCallback.From(root);
        if (callback.TxnId is not { } txnId) return BadRequest();

        // txnId is Makuta's transaction id; the collection's wording also allows it to be our own
        // reference, so both are matched. Unknown ones are looked up at Makuta all the same: its
        // answer carries our thirdPartyReference.
        var attempt = await db.MobileMoneyAttempts.FirstOrDefaultAsync(a => a.ProviderTransactionId == txnId || a.Reference == txnId, ct);
        var refund = attempt is null
            ? await db.Refunds.FirstOrDefaultAsync(r => (r.Provider == PaymentProvider.Makuta || r.Provider == PaymentProvider.MakutaCard)
                && (r.ProviderRef == txnId || r.Reference == txnId), ct)
            : null;
        var providerId = attempt?.ProviderTransactionId ?? refund?.ProviderRef ?? txnId;

        var found = await makuta.GetTransactionAsync(providerId, ct);
        if (!found.Found)
        {
            log.LogWarning("Makuta callback for {TxnId} not confirmed by Makuta ({Reason}); left for reconciliation",
                txnId, found.Description);
            return Ok();
        }

        var reference = found.Reference ?? attempt?.Reference ?? refund?.Reference;
        if (reference is null || !await IsOursAsync(reference, ct))
        {
            log.LogInformation("Makuta callback for {TxnId} isn't about a LandaDoc payment or refund ({Reference}); ignored", txnId, reference);
            return Ok();
        }
        if ((attempt is not null && attempt.Reference != reference) || (refund is not null && refund.Reference != reference))
        {
            log.LogWarning("Makuta callback for {TxnId}: Makuta's reference {Reference} isn't the one LandaDoc sent; ignored", txnId, reference);
            return Ok();
        }

        if (callback.Status is not null && !string.Equals(found.Status, callback.Status, StringComparison.OrdinalIgnoreCase))
            log.LogWarning("Makuta callback for {Reference} said {CallbackStatus} but Makuta's record says {Status}; recording the record",
                reference, callback.Status, found.Status);

        await settlement.ApplyAsync(reference, found.TransactionId ?? providerId, found.Status,
            found.Description ?? callback.Message, "callback, confirmed by Makuta", ct);
        return Ok(new { status = "received" });
    }

    // A payment prompt of ours ("<payment id N>_<guid N>") or a refund we sent ("rf_…")
    private async Task<bool> IsOursAsync(string reference, CancellationToken ct) =>
        CancellationRefunds.IsRefundReference(reference)
            ? await db.Refunds.AnyAsync(r => r.Reference == reference, ct)
            : MobileMoneySettlement.PaymentIdFrom(reference) is { } paymentId && await db.Payments.AnyAsync(p => p.Id == paymentId, ct);

    [HttpPost("{id:guid}/initiate")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> Initiate(Guid id, [FromBody] InitiatePaymentRequest request)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);

        var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == id);
        if (payment is null) return NotFound();

        // The patient pays, or the family member who booked for them (always the case for a
        // dependant, who has no account)
        var checkout = Checkout;
        payment = await checkout.BookingRowAsync(payment);
        var callerId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        if (payment.PatientId != callerId && payment.BookedByUserId != callerId) return Forbid();
        if (await checkout.RefusalAsync(payment) is { } refusal) return refusal;

        // Card isn't offered where the payer lives (DRC: mobile money or insurance only)
        var country = User.FindFirstValue(PaymentMethods.CountryClaim);
        if (!PaymentMethods.IsAllowed(request.Provider, country))
            return BadRequest(new { error = "This payment method isn't available in your country" });

        // Cash at the clinic: only the deposit is paid online, by mobile money or card
        if (request.CashAtClinic && request.Provider is not (PaymentProvider.Makuta or PaymentProvider.MakutaCard))
            return BadRequest(new { error = "The deposit for cash at the clinic is paid by mobile money or card", code = "cash_needs_deposit" });
        if (request.CashAtClinic && !await CashAtClinic.AcceptedByAsync(db, payment.DoctorId))
            return BadRequest(new { error = "This doctor doesn't take cash at the clinic", code = "cash_not_accepted" });

        return request.Provider switch
        {
            PaymentProvider.Stripe => await InitiateStripeAsync(payment),
            PaymentProvider.Makuta => await checkout.MobileMoneyAsync(payment, request.PhoneNumber, request.Operator, request.PatientFullName, request.CashAtClinic),
            PaymentProvider.MakutaCard => User.FindFirstValue(ClaimTypes.Email) is { Length: > 0 } email
                ? await checkout.CardAsync(payment, request.PhoneNumber, request.PatientFullName, country, email, request.CashAtClinic)
                : BadRequest(new { error = "Your account needs an email address to pay by card", code = "email_missing" }),
            PaymentProvider.Insurance => await InitiateInsuranceAsync(payment, request),
            _ => BadRequest()
        };
    }

    private MakutaCheckout Checkout => new(db, cfg, bus, makuta, log);

    // No money moves now: the claim goes to the doctor, who checks the patient's cover and
    // approves it (booking confirmed, insurer billed later) or declines it.
    private async Task<IActionResult> InitiateInsuranceAsync(Models.Payment payment, InitiatePaymentRequest request)
    {
        if (request.InsurerId is null || string.IsNullOrWhiteSpace(request.MemberNumber))
            return BadRequest(new { error = "Insurer and member number are required for insurance" });

        var insurer = await db.Insurers.FirstOrDefaultAsync(i => i.Id == request.InsurerId && i.IsActive);
        if (insurer is null)
            return BadRequest(new { error = "This insurer isn't accepted on LandaDoc" });

        var choice = await db.DoctorInsurerChoices.FindAsync(payment.DoctorId);
        if (choice is not null && !choice.InsurerIds.Contains(insurer.Id))
            return BadRequest(new { error = "This doctor doesn't accept this insurer" });

        // The claim covers the full consultation fee; the insurer's name is copied so the claim
        // still reads correctly if an admin renames the insurer later
        var claim = new Models.InsuranceClaim
        {
            PaymentId = payment.Id,
            AppointmentId = payment.AppointmentId,
            DoctorId = payment.DoctorId,
            PatientId = payment.PatientId,
            InsurerId = insurer.Id,
            InsurerName = insurer.Name,
            MemberNumber = request.MemberNumber.Trim(),
            MemberName = string.IsNullOrWhiteSpace(request.MemberName) ? null : request.MemberName.Trim(),
            Amount = payment.GrossAmount,
        };
        db.InsuranceClaims.Add(claim);
        await db.SaveChangesAsync();

        // Appointment stops the unpaid-booking expiry; Notification alerts the doctor
        await bus.Publish(new InsuranceClaimSubmittedEvent(
            payment.AppointmentId, payment.DoctorId, payment.PatientId, insurer.Name, DateTime.UtcNow));
        log.LogInformation("Insurance claim {ClaimId} filed for appointment {AppointmentId} with insurer {InsurerId} ({Amount}); waiting for doctor {DoctorId}",
            claim.Id, claim.AppointmentId, claim.InsurerId, claim.Amount, claim.DoctorId);

        return Ok(new InitiatePaymentResponse(
            PaymentProvider.Insurance, null, "Your claim was sent to the doctor for review."));
    }

    private async Task<IActionResult> InitiateStripeAsync(Models.Payment payment)
    {
        var frontendUrl = cfg["Frontend:PatientBaseUrl"]!.TrimEnd('/');
        var options = new SessionCreateOptions
        {
            Mode = "payment",
            LineItems =
            [
                new SessionLineItemOptions
                {
                    Quantity = 1,
                    PriceData = new SessionLineItemPriceDataOptions
                    {
                        Currency = "usd",
                        UnitAmount = (long)(payment.GrossAmount * 100),
                        ProductData = new SessionLineItemPriceDataProductDataOptions
                        {
                            Name = $"Consultation #{payment.AppointmentId}"
                        }
                    }
                }
            ],
            PaymentIntentData = new SessionPaymentIntentDataOptions
            {
                Metadata = new Dictionary<string, string> { ["payment_id"] = payment.Id.ToString() }
            },
            SuccessUrl = $"{frontendUrl}/payments/{payment.Id}/result?status=success",
            CancelUrl = $"{frontendUrl}/payments/{payment.Id}/result?status=cancelled"
        };
        var session = await new SessionService().CreateAsync(options);
        log.LogInformation("Card checkout opened for appointment {AppointmentId}: {Amount} (Stripe session {SessionId})",
            payment.AppointmentId, payment.GrossAmount, session.Id);
        return Ok(new InitiatePaymentResponse(PaymentProvider.Stripe, session.Url, null));
    }

    [HttpGet("{id:guid}")]
    [Authorize]
    public async Task<IActionResult> GetById(Guid id)
    {
        var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == id);
        if (payment is null) return NotFound();

        var callerId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var patientSide = payment.PatientId == callerId || await BookedByAsync(payment.AppointmentId, callerId);
        if (!patientSide && payment.DoctorId != callerId)
            return Forbid();

        return Ok(await WithCashAsync(payment, patientSide));
    }

    // Every payment for the calling doctor's appointments, newest first (Doctor app's Payments page);
    // a doctor's assistant sees their doctor's
    [HttpGet("doctor/me")]
    [Authorize(Roles = DoctorAssistants.DoctorAndAssistant)]
    public async Task<IActionResult> GetMineAsDoctor()
    {
        var callerId = DoctorAssistants.DoctorIdOf(User);
        var payments = await db.Payments
            .Where(p => p.DoctorId == callerId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync();
        // Cash at the clinic: when the cash was recorded as received
        var collected = await db.CashCollections
            .Where(c => c.DoctorId == callerId)
            .ToDictionaryAsync(c => c.AppointmentId, c => c.CollectedAt);
        return Ok(payments.Select(p => MapToDto(p) with
        {
            CashCollectedAt = p.CashDue > 0 && collected.TryGetValue(p.AppointmentId, out var at) ? at : null,
        }));
    }

    [HttpGet("by-appointment/{appointmentId:guid}")]
    [Authorize]
    public async Task<IActionResult> GetByAppointment(Guid appointmentId)
    {
        var payment = await db.Payments
            .Where(p => p.AppointmentId == appointmentId)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync();
        if (payment is null) return NotFound();

        // The doctor's assistant sees it too: at the desk they collect the cash left to pay
        var callerId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var patientSide = payment.PatientId == callerId || await BookedByAsync(appointmentId, callerId);
        if (!patientSide && payment.DoctorId != DoctorAssistants.DoctorIdOf(User))
            return Forbid();

        return Ok(await WithCashAsync(payment, patientSide));
    }

    // Cash at the clinic: when the cash was recorded, and the patient's code (to the patient side only:
    // the doctor must get it from the patient)
    private async Task<PaymentDto> WithCashAsync(Models.Payment payment, bool patientSide)
    {
        var dto = MapToDto(payment);
        if (payment.CashDue is not > 0) return dto;
        var collectedAt = await db.CashCollections
            .Where(c => c.AppointmentId == payment.AppointmentId)
            .Select(c => (DateTime?)c.CollectedAt)
            .FirstOrDefaultAsync();
        return dto with { CashCode = patientSide ? payment.CashCode : null, CashCollectedAt = collectedAt };
    }

    // Whether the caller booked this appointment for a family member (recorded on the row opened
    // at booking; later rows of the ledger don't repeat it)
    private Task<bool> BookedByAsync(Guid appointmentId, Guid callerId) =>
        db.Payments.AnyAsync(p => p.AppointmentId == appointmentId && p.BookedByUserId == callerId);

    private static PaymentDto MapToDto(Models.Payment p) => new(
        p.Id, p.AppointmentId, p.DoctorId, p.PatientId,
        p.GrossAmount, p.PlatformFee, p.NetAmount, p.Status, p.Provider, p.ProviderRef, p.CreatedAt, CashDue: p.CashDue);
}
