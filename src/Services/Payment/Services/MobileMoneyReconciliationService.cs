using LandaDoc.Payment.Data;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Services;

// Makuta reports a mobile money outcome by calling back, but a callback can be lost: this service
// asleep or restarting (Render's free plan), a network failure, or Makuta giving up its retries.
// Every Makuta:ReconcileIntervalSeconds this looks up, at Makuta, the prompts still unresolved
// after Makuta:ReconcileAfterSeconds, and records final ones exactly as a callback would. After
// Makuta:ReconcileForHours an attempt is left alone (the booking has long expired).
public class MobileMoneyReconciliationService(
    IServiceScopeFactory scopeFactory,
    IConfiguration cfg,
    ILogger<MobileMoneyReconciliationService> logger) : BackgroundService
{
    private const int BatchSize = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Nothing to ask without credentials (e.g. a local run without Makuta set up)
        if (string.IsNullOrWhiteSpace(cfg["Makuta:ClientId"]))
        {
            logger.LogInformation("Mobile money reconciliation off: Makuta:ClientId isn't set");
            return;
        }

        var interval = TimeSpan.FromSeconds(cfg.GetValue("Makuta:ReconcileIntervalSeconds", 60));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(interval, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Mobile money reconciliation sweep failed");
            }
        }
    }

    // One pass: public so tests can run it without waiting for the timer
    public async Task<int> SweepAsync(TimeSpan interval, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
        var makuta = scope.ServiceProvider.GetRequiredService<IMakutaClient>();
        var settlement = scope.ServiceProvider.GetRequiredService<MobileMoneySettlement>();

        var now = DateTime.UtcNow;
        var oldEnough = now.AddSeconds(-cfg.GetValue("Makuta:ReconcileAfterSeconds", 60));
        var tooOld = now.AddHours(-cfg.GetValue("Makuta:ReconcileForHours", 24));
        var checkedBefore = now - interval;

        var due = await db.MobileMoneyAttempts
            .Where(a => a.ResolvedAt == null && a.CreatedAt <= oldEnough && a.CreatedAt > tooOld
                && (a.LastCheckedAt == null || a.LastCheckedAt <= checkedBefore))
            .OrderBy(a => a.LastCheckedAt ?? a.CreatedAt)
            .Take(BatchSize)
            .ToListAsync(ct);

        var recorded = 0;
        foreach (var attempt in due)
        {
            attempt.LastCheckedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            var found = await LookUpAsync(makuta, attempt.ProviderTransactionId, attempt.Reference, ct);
            if (!found.Found || !found.IsFinal) continue;

            var outcome = await settlement.ApplyAsync(attempt.Reference, found.TransactionId ?? attempt.ProviderTransactionId,
                found.Status, found.Description, "reconciliation", ct);
            if (outcome == SettlementOutcome.Recorded)
            {
                recorded++;
                logger.LogInformation("Mobile money attempt {Reference} settled by reconciliation: {Status} (no callback had recorded it)",
                    attempt.Reference, found.Status);
            }
        }

        // Refunds sent back to patients, same idea. One Makuta still hasn't confirmed after
        // ReconcileForHours goes to the admins, who check with Makuta before sending it.
        var refunds = scope.ServiceProvider.GetRequiredService<CancellationRefunds>();
        var refundsDue = await db.Refunds
            .Where(r => r.Status == Shared.Models.RefundStatus.Processing && r.Reference != null
                && (r.Provider == Shared.Models.PaymentProvider.Makuta || r.Provider == Shared.Models.PaymentProvider.MakutaCard)
                && (r.LastCheckedAt == null || r.LastCheckedAt <= checkedBefore))
            .OrderBy(r => r.LastCheckedAt ?? r.CreatedAt)
            .Take(BatchSize)
            .ToListAsync(ct);
        foreach (var refund in refundsDue)
        {
            refund.LastCheckedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            var found = await LookUpAsync(makuta, refund.ProviderRef, refund.Reference!, ct);
            if (found.Found && found.IsFinal)
            {
                if (await refunds.ApplyPayOutOutcomeAsync(refund.Reference!, found.TransactionId, found.Status,
                        found.Description, "reconciliation", ct) == SettlementOutcome.Recorded)
                    recorded++;
            }
            else if (refund.CreatedAt <= tooOld)
            {
                await refunds.NoAnswerAsync(refund, ct);
            }
        }
        return recorded;
    }

    // Makuta looks transactions up by its own id (from its first answer); our reference is tried
    // when that id isn't known
    private static async Task<MakutaLookupResult> LookUpAsync(IMakutaClient makuta, string? providerId, string reference, CancellationToken ct)
    {
        if (providerId is not null)
        {
            var found = await makuta.GetTransactionAsync(providerId, ct);
            if (found.Found) return found;
        }
        return await makuta.GetTransactionAsync(reference, ct);
    }
}
