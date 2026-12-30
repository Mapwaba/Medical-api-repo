using LandaDoc.Payment.Data;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Services;

public enum SettlementOutcome
{
    Recorded,        // a Completed or Failed row was added to the ledger
    AlreadyRecorded, // this transaction was recorded before (callback redelivered, or the job got there first)
    NotFinal,        // Makuta hasn't finished with it yet
    UnknownPayment,  // the reference doesn't point to a payment of ours
}

// Records the final result of a mobile money prompt: one Completed or Failed ledger row, the
// matching event, and the attempt marked resolved. Shared by Makuta's callback (once a lookup at
// Makuta confirmed it) and the reconciliation job, so a payment is recorded once whichever of
// them gets there first.
public class MobileMoneySettlement(PaymentDbContext db, IPublishEndpoint bus, CancellationRefunds refunds, ILogger<MobileMoneySettlement> log)
{
    public async Task<SettlementOutcome> ApplyAsync(
        string reference, string? transactionId, string? transStatus, string? description, string source, CancellationToken ct = default)
    {
        // A refund credited back to a patient, not a payment
        if (CancellationRefunds.IsRefundReference(reference))
            return await refunds.ApplyPayOutOutcomeAsync(reference, transactionId, transStatus, description, source, ct);

        if (!MakutaStatus.IsFinal(transStatus)) return SettlementOutcome.NotFinal;

        var attempt = await db.MobileMoneyAttempts.FirstOrDefaultAsync(a => a.Reference == reference, ct);
        var paymentId = attempt?.PaymentId ?? PaymentIdFrom(reference);
        if (paymentId is null) return SettlementOutcome.UnknownPayment;

        var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        if (payment is null) return SettlementOutcome.UnknownPayment;

        // The ledger row is keyed by Makuta's transaction id (unique), or our reference without one
        var providerRef = string.IsNullOrWhiteSpace(transactionId) ? reference : transactionId;
        var succeeded = MakutaStatus.IsSuccess(transStatus);

        if (attempt?.ResolvedAt is not null || await db.Payments.AnyAsync(p => p.ProviderRef == providerRef, ct))
        {
            await MarkResolvedAsync(attempt, transStatus, ct);
            return SettlementOutcome.AlreadyRecorded;
        }

        // Fees on top of the price (MobileMoneyFees): the doctor's share is the whole price and
        // LandaDoc's fee is its 1% (what LandaDoc received = price + 1%; Makuta keeps its own fee).
        // Prompts sent before that keep the commission taken from the price at booking. A failed
        // attempt collected nothing: its row keeps the booking's own amounts (the price shown for
        // the next try stays the doctor's price).
        var (gross, platformFee, net) = succeeded && attempt?.LandaDocFee is { } landaDocFee
            ? (attempt.Amount + landaDocFee, landaDocFee, attempt.Amount)
            : (payment.GrossAmount, payment.PlatformFee, payment.NetAmount);

        // Insert a new terminal row (immutable ledger — no updates)
        var row = new Models.Payment
        {
            AppointmentId = payment.AppointmentId,
            DoctorId = payment.DoctorId,
            PatientId = payment.PatientId,
            BookedByUserId = payment.BookedByUserId,
            GrossAmount = gross,
            PlatformFee = platformFee,
            NetAmount = net,
            Status = succeeded ? PaymentStatus.Completed : PaymentStatus.Failed,
            // A Visa card paid on Makuta's card page counts as card, not mobile money
            Provider = attempt is { IsCard: true } ? PaymentProvider.MakutaCard : PaymentProvider.Makuta,
            ProviderRef = providerRef,
            // Cash at the clinic: the deposit is paid, the rest is owed to the doctor in cash
            CashDue = succeeded ? attempt?.CashDue : null,
            // ...and the code the patient gives the doctor with the cash
            CashCode = succeeded && attempt?.CashDue > 0 ? CashAtClinic.NewCode() : null,
        };
        db.Payments.Add(row);
        if (attempt is not null)
        {
            attempt.ResolvedAt = DateTime.UtcNow;
            attempt.Outcome = transStatus;
            attempt.ProviderTransactionId ??= transactionId;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The callback and the reconciliation job raced and the other one inserted the row
            // first (the unique ProviderRef index refused this one)
            db.ChangeTracker.Clear();
            return SettlementOutcome.AlreadyRecorded;
        }

        // Approved after the appointment was cancelled: refunded in full, nothing confirmed
        if (succeeded && await refunds.RefundIfCancelledAsync(row, ct))
            return SettlementOutcome.Recorded;

        if (succeeded)
        {
            await bus.Publish(new PaymentCompletedEvent(
                payment.AppointmentId, payment.DoctorId, payment.PatientId, DateTime.UtcNow,
                row.Provider, row.CashDue, row.CashCode), ct);
            log.LogInformation("Mobile money payment succeeded for appointment {AppointmentId}: {Amount} (Makuta {ProviderRef}, from {Source})",
                payment.AppointmentId, gross, providerRef, source);
        }
        else
        {
            await bus.Publish(new PaymentFailedEvent(payment.AppointmentId, description, DateTime.UtcNow), ct);
            log.LogWarning("Mobile money payment failed for appointment {AppointmentId} (Makuta {ProviderRef}, from {Source}): {Reason}",
                payment.AppointmentId, providerRef, source, description);
        }
        return SettlementOutcome.Recorded;
    }

    // Our reference is "<payment id, N format>_<attempt guid>", so a callback can be traced back to
    // its payment even for prompts sent before attempts were recorded
    public static Guid? PaymentIdFrom(string reference)
    {
        var parts = reference.Split('_', 2);
        return parts.Length == 2 && Guid.TryParseExact(parts[0], "N", out var id) ? id : null;
    }

    private async Task MarkResolvedAsync(Models.MobileMoneyAttempt? attempt, string? transStatus, CancellationToken ct)
    {
        if (attempt is null || attempt.ResolvedAt is not null) return;
        attempt.ResolvedAt = DateTime.UtcNow;
        attempt.Outcome = transStatus;
        await db.SaveChangesAsync(ct);
    }
}
