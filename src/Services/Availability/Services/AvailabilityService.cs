using System.Text.Json;
using LandaDoc.Availability.Data;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Models;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace LandaDoc.Availability.Services;

public class AvailabilityService(AvailabilityDbContext db, IConnectionMultiplexer redis) : IAvailabilityService
{
    // The day's free slots, without those that have already started on the doctor's clock
    public async Task<List<string>> GetSlotsAsync(Guid doctorId, DateOnly date, Guid? clinicId = null) =>
        (await GetSlotsWithZoneAsync(doctorId, date, clinicId)).Slots;

    // The same, with the zone of the doctor's clock the times are on. With a clinic, only the
    // times the doctor works there (and hours not tied to an establishment); without, all of them.
    public async Task<SlotsResponse> GetSlotsWithZoneAsync(Guid doctorId, DateOnly date, Guid? clinicId = null)
    {
        var day = await GetDaySlotsAsync(doctorId, date, clinicId);
        return day is null
            ? new SlotsResponse([])
            : new SlotsResponse(StillBookable(day.Slots, date, LocalClock.Now(day.TimeZone)), day.TimeZone);
    }

    // Each day from `from` on, the same as asking for it alone (each day is cached separately)
    public async Task<SlotRangeResponse> GetSlotRangeAsync(Guid doctorId, DateOnly from, int days, Guid? clinicId = null)
    {
        var result = new List<DaySlotsDto>(days);
        string? zone = null;
        for (var i = 0; i < days; i++)
        {
            var date = from.AddDays(i);
            var day = await GetSlotsWithZoneAsync(doctorId, date, clinicId);
            zone ??= day.TimeZone;
            result.Add(new DaySlotsDto(date, day.Slots));
        }
        return new SlotRangeResponse(result, zone);
    }

    // Slots on a past day, or earlier today than now (a slot that's started can't be booked)
    public static List<string> StillBookable(IEnumerable<string> slots, DateOnly date, DateTime localNow)
    {
        var today = DateOnly.FromDateTime(localNow);
        if (date < today) return [];
        if (date > today) return slots.ToList();
        var now = TimeOnly.FromDateTime(localNow);
        return slots.Where(s => TimeOnly.Parse(s) > now).ToList();
    }

    // The start times ("HH:mm") a day's hours are cut into, in order. Counted in minutes from
    // midnight: TimeOnly wraps at 24:00, so a day closing after 23:30 (e.g. 23:59 with 30-minute
    // slots) used to loop forever.
    public static IEnumerable<string> SlotTimes(TimeOnly open, TimeOnly close, int slotMinutes)
    {
        var first = (int)open.ToTimeSpan().TotalMinutes;
        var end = (int)close.ToTimeSpan().TotalMinutes;
        for (var start = first; slotMinutes > 0 && start + slotMinutes <= end; start += slotMinutes)
            yield return TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(start)).ToString("HH:mm");
    }

    // The rows of a day that apply at a clinic: its own, plus hours not tied to an establishment
    private static bool AppliesAt(Models.Schedule row, Guid? clinicId) =>
        clinicId is null || row.ClinicId is null || row.ClinicId == clinicId;

    // What's cached: the day's free slots before the clock is applied, and the doctor's zone
    private record DaySlots(string TimeZone, List<string> Slots);

    // One Redis hash per doctor and day, one field per clinic asked about ("all" without one),
    // so a booking or a schedule change clears every clinic's list of that day at once
    private static string CacheKey(Guid doctorId, DateOnly date) => $"slots2:{doctorId}:{date:yyyy-MM-dd}";
    private static string CacheField(Guid? clinicId) => clinicId?.ToString() ?? "all";

    private async Task<DaySlots?> GetDaySlotsAsync(Guid doctorId, DateOnly date, Guid? clinicId)
    {
        // 1. Check Redis cache first
        var cache = redis.GetDatabase();
        var cacheKey = CacheKey(doctorId, date);
        var cached = await cache.HashGetAsync(cacheKey, CacheField(clinicId));
        if (cached.HasValue)
        {
            try
            {
                if (JsonSerializer.Deserialize<DaySlots>(cached!) is { Slots: not null } hit) return hit;
            }
            catch (JsonException) { }
        }

        // 2. Compute from database
        // System.DayOfWeek and DayOfWeekEnum share identical member names.
        var day = Enum.Parse<DayOfWeekEnum>(date.DayOfWeek.ToString());
        var rows = (await db.Schedules
                .Where(s => s.DoctorId == doctorId && s.Day == day)
                .ToListAsync())
            .Where(r => AppliesAt(r, clinicId))
            .ToList();
        if (rows.Count == 0) return null;

        // Every establishment's times that day, in order
        var slots = rows.SelectMany(r => SlotTimes(r.OpenTime, r.CloseTime, r.SlotMinutes))
            .Distinct().Order(StringComparer.Ordinal).ToList();

        // Subtract booked and blocked: the doctor is one person, so a booking at any of their
        // establishments takes that time everywhere
        var dayStart = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var dayEnd = date.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
        var booked = await db.Appointments
            .Where(a => a.DoctorId == doctorId
                && a.SlotStart >= dayStart && a.SlotStart <= dayEnd
                && a.Status != AppointmentStatus.Cancelled)
            .Select(a => a.SlotStart.ToString("HH:mm"))
            .ToListAsync();

        var blocked = await db.BlockedSlots
            .Where(b => b.DoctorId == doctorId
                && b.SlotStart >= dayStart && b.SlotStart <= dayEnd)
            .Select(b => b.SlotStart.ToString("HH:mm"))
            .ToListAsync();

        var unavailable = booked.Concat(blocked).ToHashSet();
        // All of a doctor's days share one zone (see SetScheduleAsync)
        var result = new DaySlots(rows[0].TimeZone, slots.Where(s => !unavailable.Contains(s)).ToList());

        // 3. Store in Redis for 60 seconds
        await cache.HashSetAsync(cacheKey, CacheField(clinicId), JsonSerializer.Serialize(result));
        await cache.KeyExpireAsync(cacheKey, TimeSpan.FromSeconds(60));
        return result;
    }

    // ── Blocked slots (doctors taking time out of their schedule) ──────────

    public async Task<List<BlockedSlotDto>> GetBlockedAsync(Guid doctorId, DateOnly from, int days)
    {
        var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = from.AddDays(days).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return await db.BlockedSlots
            .Where(b => b.DoctorId == doctorId && b.SlotStart >= start && b.SlotStart < end)
            .OrderBy(b => b.SlotStart)
            .Select(b => new BlockedSlotDto(b.SlotStart, b.Reason))
            .ToListAsync();
    }

    public async Task<int> BlockAsync(Guid doctorId, IEnumerable<DateTime> slotStarts, string? reason)
    {
        var wanted = slotStarts.Select(Normalize).Distinct().ToList();
        var existing = await db.BlockedSlots
            .Where(b => b.DoctorId == doctorId && wanted.Contains(b.SlotStart))
            .Select(b => b.SlotStart)
            .ToListAsync();
        var added = wanted.Except(existing).ToList();
        foreach (var slotStart in added)
            db.BlockedSlots.Add(new Models.BlockedSlot { DoctorId = doctorId, SlotStart = slotStart, Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim() });
        await db.SaveChangesAsync();
        await InvalidateDaysAsync(doctorId, added);
        return added.Count;
    }

    public async Task<int> UnblockAsync(Guid doctorId, IEnumerable<DateTime> slotStarts)
    {
        var wanted = slotStarts.Select(Normalize).Distinct().ToList();
        var blocked = await db.BlockedSlots
            .Where(b => b.DoctorId == doctorId && wanted.Contains(b.SlotStart))
            .ToListAsync();
        db.BlockedSlots.RemoveRange(blocked);
        await db.SaveChangesAsync();
        await InvalidateDaysAsync(doctorId, blocked.Select(b => b.SlotStart));
        return blocked.Count;
    }

    // Whether every one of these times falls within the doctor's hours at one of `clinics` (or
    // hours not tied to an establishment): an assistant only takes out their own places' times
    public async Task<bool> AllWithinClinicsAsync(Guid doctorId, IEnumerable<DateTime> slotStarts, IReadOnlyList<Guid> clinics)
    {
        var rows = (await db.Schedules.Where(s => s.DoctorId == doctorId).ToListAsync())
            .Where(r => r.ClinicId is null || clinics.Contains(r.ClinicId.Value))
            .ToList();
        return slotStarts.Select(Normalize).All(start =>
        {
            var day = Enum.Parse<DayOfWeekEnum>(start.DayOfWeek.ToString());
            var time = TimeOnly.FromDateTime(start);
            return rows.Any(r => r.Day == day && time >= r.OpenTime && time < r.CloseTime);
        });
    }

    // Slot times are wall-clock values stored as UTC-kind, to the minute (like appointments)
    private static DateTime Normalize(DateTime slotStart) =>
        DateTime.SpecifyKind(new DateTime(slotStart.Year, slotStart.Month, slotStart.Day, slotStart.Hour, slotStart.Minute, 0), DateTimeKind.Utc);

    private async Task InvalidateDaysAsync(Guid doctorId, IEnumerable<DateTime> slotStarts)
    {
        foreach (var date in slotStarts.Select(DateOnly.FromDateTime).Distinct())
            await InvalidateCacheAsync(doctorId, date);
    }

    // Call this whenever a booking is created or cancelled
    public async Task InvalidateCacheAsync(Guid doctorId, DateOnly date)
    {
        var cache = redis.GetDatabase();
        await cache.KeyDeleteAsync(CacheKey(doctorId, date));
    }

    // ── Weekly hours, per establishment ───────────────────────────────────

    // All the doctor's hours, or (an assistant limited to some establishments) those at their
    // places plus hours not tied to one
    public async Task<List<ScheduleDayDto>> GetScheduleAsync(Guid doctorId, IReadOnlyList<Guid>? clinics = null) =>
        (await db.Schedules.Where(s => s.DoctorId == doctorId).ToListAsync())
            .Where(s => clinics is null || s.ClinicId is null || clinics.Contains(s.ClinicId.Value))
            .OrderBy(s => s.Day).ThenBy(s => s.OpenTime)
            .Select(s => new ScheduleDayDto(s.Day, s.OpenTime, s.CloseTime, s.SlotMinutes, s.ClinicId))
            .ToList();

    // Replaces the doctor's weekly hours. An assistant limited to some establishments
    // (`clinics`) replaces only those places' hours and keeps the rest; they can't set hours for
    // another place or hours not tied to one. Hours at two places can't overlap on the same day
    // (the doctor can't be in two places), nor two ranges at the same place. Without a (known)
    // time zone, the one the doctor's hours were in before is kept.
    public async Task<ScheduleSaveResult> SetScheduleAsync(Guid doctorId, List<ScheduleDayDto> days, string? timeZone = null,
        IReadOnlyList<Guid>? clinics = null)
    {
        if (days.Any(d => d.CloseTime <= d.OpenTime))
            return new ScheduleSaveResult(ScheduleSaveStatus.EndsBeforeStart, days.First(d => d.CloseTime <= d.OpenTime).Day);
        if (clinics is not null && days.Any(d => d.ClinicId is null || !clinics.Contains(d.ClinicId.Value)))
            return new ScheduleSaveResult(ScheduleSaveStatus.NotYourClinic);

        var existing = await db.Schedules.Where(s => s.DoctorId == doctorId).ToListAsync();
        var replaced = clinics is null
            ? existing
            : existing.Where(s => s.ClinicId is not null && clinics.Contains(s.ClinicId.Value)).ToList();
        var kept = existing.Except(replaced).ToList();

        var all = kept.Select(s => new ScheduleDayDto(s.Day, s.OpenTime, s.CloseTime, s.SlotMinutes, s.ClinicId)).Concat(days).ToList();
        if (FirstOverlap(all) is { } clash)
            return new ScheduleSaveResult(ScheduleSaveStatus.Overlap, clash.Day, clash.OtherClinicId);

        var zone = LocalClock.IsKnown(timeZone) ? timeZone!
            : existing.FirstOrDefault()?.TimeZone ?? LocalClock.DefaultTimeZone;
        db.Schedules.RemoveRange(replaced);
        foreach (var day in days)
        {
            db.Schedules.Add(new Models.Schedule
            {
                DoctorId = doctorId,
                ClinicId = day.ClinicId,
                Day = day.Day,
                OpenTime = day.OpenTime,
                CloseTime = day.CloseTime,
                SlotMinutes = day.SlotMinutes,
                TimeZone = zone,
            });
        }
        // One clock for all of a doctor's hours, whoever saved last
        foreach (var row in kept) row.TimeZone = zone;
        await db.SaveChangesAsync();
        await InvalidateWeekAheadAsync(doctorId);
        return new ScheduleSaveResult(ScheduleSaveStatus.Success);
    }

    // Two ranges on the same day that share a minute; the clinic of the one already there
    public static (DayOfWeekEnum Day, Guid? OtherClinicId)? FirstOverlap(IReadOnlyList<ScheduleDayDto> hours)
    {
        foreach (var group in hours.GroupBy(h => h.Day))
        {
            var ordered = group.OrderBy(h => h.OpenTime).ToList();
            for (var i = 1; i < ordered.Count; i++)
                if (ordered[i].OpenTime < ordered[i - 1].CloseTime)
                    return (group.Key, ordered[i - 1].ClinicId);
        }
        return null;
    }

    // New hours change the free times of the coming days: drop what's cached for them
    private async Task InvalidateWeekAheadAsync(Guid doctorId)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        for (var i = -1; i < 63; i++)
            await InvalidateCacheAsync(doctorId, today.AddDays(i));
    }
}

public enum ScheduleSaveStatus { Success, EndsBeforeStart, Overlap, NotYourClinic }

public record ScheduleSaveResult(ScheduleSaveStatus Status, DayOfWeekEnum? Day = null, Guid? OtherClinicId = null);
