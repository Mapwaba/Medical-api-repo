using LandaDoc.Payment.Data;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Services;

// The lists behind the Daily / Weekly / Monthly reports. The web apps group them by period
// themselves; these only pick the rows. A patient's lists cover their own bookings and the ones
// they made for family members; an admin's cover everyone, limited to a date range (UTC).
public class ReportQueries(PaymentDbContext db)
{
    // ── Patient ─────────────────────────────────────────────────────

    // Every ledger row of the patient's bookings, newest first, with the mobile money operator
    public async Task<List<PaymentDto>> PatientPaymentsAsync(Guid patientId)
    {
        var bookings = PatientBookings(patientId);
        var rows = await db.Payments.AsNoTracking()
            .Where(p => bookings.Contains(p.AppointmentId))
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync();
        return await WithOperatorsAsync(rows);
    }

    public async Task<List<InsuranceClaimDto>> PatientClaimsAsync(Guid patientId)
    {
        var bookings = PatientBookings(patientId);
        var claims = await db.InsuranceClaims.AsNoTracking()
            .Where(c => bookings.Contains(c.AppointmentId))
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();
        return claims.Select(ToDto).ToList();
    }

    public async Task<List<RefundDto>> PatientRefundsAsync(Guid patientId)
    {
        var bookings = PatientBookings(patientId);
        var refunds = await db.Refunds.AsNoTracking()
            .Where(r => bookings.Contains(r.AppointmentId))
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync();
        return refunds.Select(ToDto).ToList();
    }

    // The bookings for the patient, and those they made for someone else (recorded on the
    // Pending row opened at booking)
    private IQueryable<Guid> PatientBookings(Guid patientId) => db.Payments
        .Where(p => p.PatientId == patientId || p.BookedByUserId == patientId)
        .Select(p => p.AppointmentId);

    // ── Admin ───────────────────────────────────────────────────────

    public async Task<List<PaymentDto>> AllPaymentsAsync(DateTime? from, DateTime? to)
    {
        var (start, end) = (Utc(from), Utc(to));
        var rows = await db.Payments.AsNoTracking()
            .Where(p => (start == null || p.CreatedAt >= start) && (end == null || p.CreatedAt < end))
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync();
        return await WithOperatorsAsync(rows);
    }

    public async Task<List<RefundDto>> AllRefundsAsync(DateTime? from, DateTime? to)
    {
        var (start, end) = (Utc(from), Utc(to));
        var refunds = await db.Refunds.AsNoTracking()
            .Where(r => (start == null || r.CreatedAt >= start) && (end == null || r.CreatedAt < end))
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync();
        return refunds.Select(ToDto).ToList();
    }

    public async Task<List<PayoutDto>> AllPayoutsAsync(DateTime? from, DateTime? to)
    {
        var (start, end) = (Utc(from), Utc(to));
        var payouts = await db.DoctorPayouts.AsNoTracking()
            .Where(p => (start == null || p.PaidAt >= start) && (end == null || p.PaidAt < end))
            .OrderByDescending(p => p.PaidAt)
            .ToListAsync();
        return payouts.Select(p => new PayoutDto(p.Id, p.DoctorId, p.Amount, p.PaidTo, p.Reference, p.Note, p.PaidAt)).ToList();
    }

    // ── Shared ──────────────────────────────────────────────────────

    // Mobile money rows get the operator the patient paid with: the prompt that succeeded for the
    // booking, else the last one sent. Prompts are kept against the booking's Pending row.
    private async Task<List<PaymentDto>> WithOperatorsAsync(List<Models.Payment> rows)
    {
        var bookings = rows.Where(p => p.Provider == PaymentProvider.Makuta).Select(p => p.AppointmentId).Distinct().ToList();
        var prompts = bookings.Count == 0 ? [] : await (
            from a in db.MobileMoneyAttempts.AsNoTracking()
            join p in db.Payments.AsNoTracking() on a.PaymentId equals p.Id
            where bookings.Contains(p.AppointmentId)
            select new { p.AppointmentId, a.Operator, a.Outcome, a.CreatedAt }).ToListAsync();
        var operators = prompts
            .GroupBy(a => a.AppointmentId)
            .ToDictionary(g => g.Key, g => g
                .OrderBy(a => a.Outcome == "Success" ? 1 : 0).ThenBy(a => a.CreatedAt)
                .Last().Operator);

        // Cash at the clinic: when the cash left to pay was recorded as received
        var cashBookings = rows.Where(p => p.CashDue > 0).Select(p => p.AppointmentId).Distinct().ToList();
        var collected = cashBookings.Count == 0 ? [] : await db.CashCollections.AsNoTracking()
            .Where(c => cashBookings.Contains(c.AppointmentId))
            .ToDictionaryAsync(c => c.AppointmentId, c => c.CollectedAt);

        return rows.Select(p => ToDto(p) with
        {
            Operator = p.Provider == PaymentProvider.Makuta && operators.TryGetValue(p.AppointmentId, out var op) ? op : null,
            CashCollectedAt = p.CashDue > 0 && collected.TryGetValue(p.AppointmentId, out var at) ? at : null,
        }).ToList();
    }

    // Query strings bind to local or unspecified times; the database holds UTC
    private static DateTime? Utc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Utc } v => v,
        { Kind: DateTimeKind.Local } v => v.ToUniversalTime(),
        var v => DateTime.SpecifyKind(v.Value, DateTimeKind.Utc),
    };

    private static PaymentDto ToDto(Models.Payment p) => new(
        p.Id, p.AppointmentId, p.DoctorId, p.PatientId,
        p.GrossAmount, p.PlatformFee, p.NetAmount, p.Status, p.Provider, p.ProviderRef, p.CreatedAt, CashDue: p.CashDue);

    private static InsuranceClaimDto ToDto(Models.InsuranceClaim c) => new(
        c.Id, c.PaymentId, c.AppointmentId, c.DoctorId, c.PatientId,
        c.InsurerId, c.InsurerName, c.MemberNumber, c.MemberName,
        c.Amount, c.Status, c.Note, c.InsurerReference, c.CreatedAt, c.UpdatedAt, c.AuthorizationReference);

    private static RefundDto ToDto(Models.Refund r) => new(
        r.Id, r.AppointmentId, r.DoctorId, r.PatientId, r.Amount, r.PaidAmount, r.Percent, r.Provider, r.Status,
        r.PhoneNumber, r.Operator, r.PayerName, r.ProviderRef, r.Note, r.CreatedAt, r.CompletedAt);
}
