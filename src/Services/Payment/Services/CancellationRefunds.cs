using LandaDoc.Payment.Data;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Services;

// What a cancelled appointment does to its payment (rules in CancellationPolicy):
//  - unpaid: the ledger is closed (a Failed row marked "cancelled_<appointment>") and any claim
//    waiting for the doctor is cancelled. If the patient's payment still comes through later, it
//    is refunded in full (RefundIfCancelledAsync).
//  - paid by insurance: the claim is cancelled and the insurer never billed; a Refunded row takes
//    the visit out of the doctor's figures.
//  - paid by card or mobile money: a Refunded row for the refunded share (so the doctor's balance
//    drops at once) and a Refund that sends it: Stripe for a card, a Makuta "btoc" transfer to the
//    number that paid for mobile money. Whatever can't go automatically waits as ToSendByHand
//    for an admin.
public class CancellationRefunds(
    PaymentDbContext db,
    IMakutaClient makuta,
    IStripeRefunds stripe,
    IPublishEndpoint bus,
    IConfiguration cfg,
    ILogger<CancellationRefunds> log)
{
    private const string CancelledMarker = "cancelled_";
    private const string RefundReferencePrefix = "rf_";

    public static string CancelledRef(Guid appointmentId) => $"{CancelledMarker}{appointmentId:N}";

    // Whether the booking whose latest ledger row this is still waits for payment: Pending, or
    // after a failed payment attempt (the patient may try again until the time to pay runs out) —
    // but not once it was released or cancelled (the CancelledRef marker)
    public static bool AwaitingPayment(Models.Payment latest) =>
        latest.Status == PaymentStatus.Pending
        || (latest.Status == PaymentStatus.Failed && latest.ProviderRef != CancelledRef(latest.AppointmentId));

    // Our Makuta references for refunds ("rf_<refund id N>_<n>"), told apart from payment
    // prompts ("<payment id N>_<guid N>") in callbacks and by reconciliation
    public static bool IsRefundReference(string? reference) =>
        reference is not null && reference.StartsWith(RefundReferencePrefix, StringComparison.Ordinal);

    public async Task HandleCancellationAsync(AppointmentCancelledEvent msg, CancellationToken ct = default)
    {
        var latest = await db.Payments
            .Where(p => p.AppointmentId == msg.AppointmentId)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (latest is null) return;   // never priced (Payment didn't see the booking)

        // A claim still open no longer pays for anything: the insurer is never billed
        var claims = await db.InsuranceClaims
            .Where(c => c.AppointmentId == msg.AppointmentId
                && (c.Status == InsuranceClaimStatus.Submitted || c.Status == InsuranceClaimStatus.Approved))
            .ToListAsync(ct);
        foreach (var claim in claims)
        {
            claim.Status = InsuranceClaimStatus.Cancelled;
            claim.UpdatedAt = DateTime.UtcNow;
        }

        // Unpaid (never paid, or only failed attempts): close it like a Pending booking
        switch (AwaitingPayment(latest) ? PaymentStatus.Pending : latest.Status)
        {
            case PaymentStatus.Pending:
                db.Payments.Add(Row(latest, PaymentStatus.Failed, latest.GrossAmount, latest.PlatformFee, latest.Provider, CancelledRef(msg.AppointmentId)));
                await SaveIgnoringDuplicateAsync(ct);
                log.LogInformation("Payment for appointment {AppointmentId} closed: cancelled before it was paid", msg.AppointmentId);
                return;

            case PaymentStatus.Completed when latest.Provider == PaymentProvider.Insurance:
                db.Payments.Add(Row(latest, PaymentStatus.Refunded, latest.GrossAmount, latest.PlatformFee, PaymentProvider.Insurance, null));
                await db.SaveChangesAsync(ct);
                log.LogInformation("Insurance claim(s) for appointment {AppointmentId} cancelled with the appointment; the insurer won't be billed", msg.AppointmentId);
                return;

            case PaymentStatus.Completed:
                // Paid while the cancellation was on its way: the patient didn't keep the visit
                // knowing it was paid, so it all goes back
                var percent = msg.WasPaid ? msg.RefundPercent : 100;
                if (percent <= 0)
                {
                    await db.SaveChangesAsync(ct);
                    log.LogInformation("Appointment {AppointmentId} cancelled under {Hours} h before: nothing refunded", msg.AppointmentId, CancellationPolicy.HalfRefundFrom.TotalHours);
                    return;
                }
                await CreateAndSendAsync(latest, percent, ct);
                return;

            default:
                await db.SaveChangesAsync(ct);   // Failed or already Refunded: nothing was kept
                return;
        }
    }

    // Called when a payment completes: if its appointment was cancelled before it came through,
    // it's refunded in full and the caller doesn't confirm anything. True when that was the case.
    public async Task<bool> RefundIfCancelledAsync(Models.Payment completed, CancellationToken ct = default)
    {
        var marker = CancelledRef(completed.AppointmentId);
        if (!await db.Payments.AnyAsync(p => p.ProviderRef == marker, ct)) return false;
        if (!await db.Refunds.AnyAsync(r => r.AppointmentId == completed.AppointmentId, ct))
        {
            log.LogWarning("Payment for appointment {AppointmentId} came through after it was cancelled; refunding it in full", completed.AppointmentId);
            await CreateAndSendAsync(completed, 100, ct);
        }
        return true;
    }

    private async Task CreateAndSendAsync(Models.Payment paid, int percent, CancellationToken ct)
    {
        var provider = paid.Provider ?? PaymentProvider.Stripe;
        // Mobile money / card through Makuta: the prompt that paid (its number gets the money back)
        var attempt = provider is PaymentProvider.Makuta or PaymentProvider.MakutaCard
            ? await db.MobileMoneyAttempts
                .Where(a => a.ProviderTransactionId == paid.ProviderRef || a.Reference == paid.ProviderRef)
                .FirstOrDefaultAsync(ct)
            : null;

        // A refund only gives back the doctor's fee (decided 2026-11-26). With fees on top of the
        // price (MobileMoneyFees) LandaDoc keeps its 1% and Makuta its own fee: the share is of the
        // price alone, all of it taken back from the doctor (no LandaDoc fee on it). Payments made
        // before fees were on top: the share of what was paid, as it was.
        var (basis, amount, fee) = attempt?.LandaDocFee is not null
            ? (attempt.Amount, CancellationPolicy.Share(attempt.Amount, percent), 0m)
            : (paid.GrossAmount, CancellationPolicy.Share(paid.GrossAmount, percent), CancellationPolicy.Share(paid.PlatformFee, percent));
        var refund = new Models.Refund
        {
            AppointmentId = paid.AppointmentId,
            DoctorId = paid.DoctorId,
            PatientId = paid.PatientId,
            PaymentRowId = paid.Id,
            Amount = amount,
            PaidAmount = basis,   // what the percentage applies to: the consultation fee
            Percent = percent,
            Provider = provider,
            PhoneNumber = attempt?.PhoneNumber,
            Operator = attempt?.Operator,
            PayerName = attempt?.PayerName,
            PayerEmail = attempt?.PayerEmail,
        };

        db.Payments.Add(Row(paid, PaymentStatus.Refunded, amount, fee, refund.Provider, null));
        db.Refunds.Add(refund);
        if (!await SaveIgnoringDuplicateAsync(ct)) return;   // redelivered: the first one is on it

        log.LogInformation("Refund {RefundId} of {Amount} ({Percent}% of the consultation fee {Basis}; paid {Paid}) for appointment {AppointmentId} by {Provider}",
            refund.Id, amount, percent, basis, paid.GrossAmount, paid.AppointmentId, refund.Provider);
        await SendAsync(refund, paid.ProviderRef, ct);
    }

    // Admin: try the automatic refund again (after topping up LandaDoc's Makuta balance, say)
    public async Task RetryAsync(Models.Refund refund, CancellationToken ct = default)
    {
        if (refund.Status != RefundStatus.ToSendByHand) return;
        var paid = await db.Payments.FirstOrDefaultAsync(p => p.Id == refund.PaymentRowId, ct);
        refund.Status = RefundStatus.Processing;
        refund.Note = null;
        await SendAsync(refund, paid?.ProviderRef, ct);
    }

    private async Task SendAsync(Models.Refund refund, string? paidRef, CancellationToken ct)
    {
        if (refund.Provider == PaymentProvider.Stripe)
        {
            if (paidRef is null)
            {
                await ToSendByHandAsync(refund, "Card payment reference not found", ct);
                return;
            }
            var result = await stripe.RefundAsync(paidRef, refund.Amount, refund.Id.ToString("N"), ct);
            if (!result.Success)
            {
                await ToSendByHandAsync(refund, $"Stripe: {result.Error}", ct);
                return;
            }
            refund.ProviderRef = result.RefundId;
            await CompleteAsync(refund, ct);
            return;
        }

        var card = refund.Provider == PaymentProvider.MakutaCard;
        // Card (Visa / Mastercard) through Makuta: back to the card that paid, found by the payer's
        // phone and email as Makuta asked for them. Mobile money: back to the number that paid.
        if (card ? string.IsNullOrWhiteSpace(refund.PhoneNumber) || string.IsNullOrWhiteSpace(refund.PayerEmail)
                 : string.IsNullOrWhiteSpace(refund.PhoneNumber) || refund.Operator is null)
        {
            await ToSendByHandAsync(refund, card ? "The card payer's phone or email isn't known" : "The number that paid isn't known", ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(cfg["Makuta:ClientId"]))
        {
            await ToSendByHandAsync(refund, "Makuta isn't set up", ct);
            return;
        }

        var tries = refund.Reference is null ? 1 : int.TryParse(refund.Reference.Split('_').Last(), out var n) ? n + 1 : 2;
        refund.Reference = $"{RefundReferencePrefix}{refund.Id:N}_{tries}";
        var sent = card
            ? await makuta.RefundToCardAsync(refund.Reference, refund.Amount, refund.PhoneNumber!, refund.PayerEmail!, "LandaDoc refund", ct)
            : await makuta.PayOutAsync(refund.Reference, refund.Amount, refund.PhoneNumber!, refund.Operator!.Value, "LandaDoc refund", ct);
        if (!sent.Success)
        {
            await ToSendByHandAsync(refund, $"Makuta: {sent.Message ?? "refused"}", ct);
            return;
        }
        refund.ProviderRef = sent.TransactionId;
        refund.Status = RefundStatus.Processing;
        await db.SaveChangesAsync(ct);
        log.LogInformation("Refund {RefundId}: {Amount} sent to Makuta {Way} ({Reference}, Makuta {TransactionId})",
            refund.Id, refund.Amount, card ? "to the card" : $"via {refund.Operator}", refund.Reference, sent.TransactionId);
    }

    // Makuta's final word on a refund transfer (callback or reconciliation)
    public async Task<SettlementOutcome> ApplyPayOutOutcomeAsync(
        string reference, string? transactionId, string? status, string? description, string source, CancellationToken ct = default)
    {
        if (!MakutaStatus.IsFinal(status)) return SettlementOutcome.NotFinal;
        var refund = await db.Refunds.FirstOrDefaultAsync(r => r.Reference == reference, ct);
        if (refund is null) return SettlementOutcome.UnknownPayment;
        if (refund.Status != RefundStatus.Processing) return SettlementOutcome.AlreadyRecorded;

        refund.ProviderRef = transactionId ?? refund.ProviderRef;
        if (MakutaStatus.IsSuccess(status))
        {
            await CompleteAsync(refund, ct);
            log.LogInformation("Refund {RefundId} paid out by Makuta (from {Source})", refund.Id, source);
        }
        else
        {
            await ToSendByHandAsync(refund, $"Makuta: {description ?? status}", ct);
        }
        return SettlementOutcome.Recorded;
    }

    // Makuta never confirmed the transfer either way: an admin checks with Makuta first, so the
    // patient isn't paid twice
    public Task NoAnswerAsync(Models.Refund refund, CancellationToken ct = default) =>
        ToSendByHandAsync(refund, "Makuta hasn't confirmed this transfer: check with Makuta before sending it", ct);

    // Admin sent it outside the app (Makuta, Stripe dashboard, cash) and records it
    public async Task MarkSentByHandAsync(Models.Refund refund, Guid adminId, string? reference, string? note, CancellationToken ct = default)
    {
        refund.ProviderRef = string.IsNullOrWhiteSpace(reference) ? refund.ProviderRef : reference.Trim();
        refund.Note = string.IsNullOrWhiteSpace(note) ? refund.Note : note.Trim();
        refund.CompletedByAdminId = adminId;
        await CompleteAsync(refund, ct);
        log.LogInformation("Refund {RefundId} of {Amount} marked as sent by admin {AdminId}", refund.Id, refund.Amount, adminId);
    }

    private async Task CompleteAsync(Models.Refund refund, CancellationToken ct)
    {
        refund.Status = RefundStatus.Completed;
        refund.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await bus.Publish(new RefundCompletedEvent(refund.AppointmentId, refund.PatientId, refund.Amount, refund.Provider, DateTime.UtcNow), ct);
    }

    private async Task ToSendByHandAsync(Models.Refund refund, string reason, CancellationToken ct)
    {
        refund.Status = RefundStatus.ToSendByHand;
        refund.Note = reason.Length > 300 ? reason[..300] : reason;
        await db.SaveChangesAsync(ct);
        log.LogWarning("Refund {RefundId} of {Amount} for appointment {AppointmentId} must be sent by an admin: {Reason}",
            refund.Id, refund.Amount, refund.AppointmentId, reason);
    }

    private static Models.Payment Row(Models.Payment from, PaymentStatus status, decimal gross, decimal fee, PaymentProvider? provider, string? providerRef) => new()
    {
        AppointmentId = from.AppointmentId,
        DoctorId = from.DoctorId,
        PatientId = from.PatientId,
        BookedByUserId = from.BookedByUserId,
        GrossAmount = gross,
        PlatformFee = fee,
        NetAmount = gross - fee,
        Status = status,
        Provider = provider,
        ProviderRef = providerRef,
    };

    // False when a unique index refused the rows: this event was already handled
    private async Task<bool> SaveIgnoringDuplicateAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }
}
