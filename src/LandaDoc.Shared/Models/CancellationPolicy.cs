namespace LandaDoc.Shared.Models;

// How much of a paid consultation goes back to the patient when an appointment is cancelled
// (decided 2026-10-11). The doctor cancelling always refunds everything. The patient (or the
// family member who booked) gets everything back 48 hours or more before the slot, half between
// 48 and 24 hours, and nothing under 24 hours. Insurance is never billed for a cancelled visit,
// whatever the timing. Times are wall-clock times on the doctor's clock, like the slots.
public static class CancellationPolicy
{
    public static readonly TimeSpan FullRefundFrom = TimeSpan.FromHours(48);
    public static readonly TimeSpan HalfRefundFrom = TimeSpan.FromHours(24);

    public static int RefundPercent(CancelledBy by, DateTime slotStart, DateTime now)
    {
        if (by == CancelledBy.Doctor) return 100;
        var ahead = slotStart - now;
        return ahead >= FullRefundFrom ? 100 : ahead >= HalfRefundFrom ? 50 : 0;
    }

    // A percentage of an amount, to the cent (half a cent rounds up)
    public static decimal Share(decimal amount, int percent) =>
        Math.Round(amount * percent / 100m, 2, MidpointRounding.AwayFromZero);
}
