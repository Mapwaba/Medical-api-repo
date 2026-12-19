using LandaDoc.Shared.Models;

namespace LandaDoc.Appointment.Services;

// How long an unpaid (Pending) booking keeps its time slot. Decided 2026-12-02: 24 hours, so the
// patient can find time to pay, but never past the appointment itself.
//
// Slot times are wall-clock times on the doctor's clock, stored as if they were UTC; this service
// doesn't know each doctor's zone, so it reads them on Booking:TimeZone (Kinshasa by default), the
// same clock it uses to refuse slots that have already started.
public static class BookingHold
{
    public const int DefaultUnpaidMinutes = 24 * 60;

    // "Now" on the slots' clock, in the form slot times are stored (Kind = Utc), for queries
    public static DateTime SlotClockNow(IConfiguration cfg, DateTime utcNow) =>
        DateTime.SpecifyKind(LocalClock.Now(TimeZone(cfg), utcNow), DateTimeKind.Utc);

    // The real UTC moment an appointment starts
    public static DateTime SlotStartUtc(IConfiguration cfg, DateTime slotStart) =>
        LocalClock.ToUtc(slotStart, TimeZone(cfg));

    // The latest a booking can be held unpaid: the given moment, or the appointment if sooner
    public static DateTime NotPastSlot(IConfiguration cfg, DateTime dueAtUtc, DateTime slotStart)
    {
        var startsAt = SlotStartUtc(cfg, slotStart);
        return dueAtUtc < startsAt ? dueAtUtc : startsAt;
    }

    private static string TimeZone(IConfiguration cfg) => cfg["Booking:TimeZone"] ?? LocalClock.DefaultTimeZone;
}
