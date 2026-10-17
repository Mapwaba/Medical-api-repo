using LandaDoc.Availability.Models;
using LandaDoc.Availability.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Models;

namespace LandaDoc.Availability.Tests;

// A doctor working at several establishments: hours per place, never two places at once, and
// assistants who only keep their own place's hours
public class ClinicHoursTests
{
    private static readonly Guid Ngaliema = Guid.NewGuid();
    private static readonly Guid Kintambo = Guid.NewGuid();
    private static readonly Guid Gombe = Guid.NewGuid();

    // Every day: mornings at Ngaliema, afternoons at Kintambo
    private static List<ScheduleDayDto> MorningsAndAfternoons() => Enum.GetValues<DayOfWeekEnum>().SelectMany(d => new[]
    {
        new ScheduleDayDto(d, new TimeOnly(8, 0), new TimeOnly(10, 0), 60, Ngaliema),
        new ScheduleDayDto(d, new TimeOnly(14, 0), new TimeOnly(16, 0), 60, Kintambo),
    }).ToList();

    private static DateOnly Tomorrow => DateOnly.FromDateTime(LocalClock.Now(null)).AddDays(1);

    [Fact]
    public async Task Each_establishment_offers_only_the_hours_worked_there()
    {
        var service = SlotTimingTests.Service(out _);
        var doctorId = Guid.NewGuid();
        Assert.Equal(ScheduleSaveStatus.Success, (await service.SetScheduleAsync(doctorId, MorningsAndAfternoons())).Status);

        Assert.Equal(["08:00", "09:00"], await service.GetSlotsAsync(doctorId, Tomorrow, Ngaliema));
        Assert.Equal(["14:00", "15:00"], await service.GetSlotsAsync(doctorId, Tomorrow, Kintambo));
        Assert.Empty(await service.GetSlotsAsync(doctorId, Tomorrow, Gombe));
        Assert.Equal(["08:00", "09:00", "14:00", "15:00"], await service.GetSlotsAsync(doctorId, Tomorrow));
    }

    [Fact]
    public async Task Hours_saved_before_establishments_had_their_own_are_offered_everywhere()
    {
        var service = SlotTimingTests.Service(out _);
        var doctorId = Guid.NewGuid();
        await service.SetScheduleAsync(doctorId,
            Enum.GetValues<DayOfWeekEnum>().Select(d => new ScheduleDayDto(d, new TimeOnly(9, 0), new TimeOnly(10, 0), 30)).ToList());

        Assert.Equal(["09:00", "09:30"], await service.GetSlotsAsync(doctorId, Tomorrow, Ngaliema));
        Assert.Equal(["09:00", "09:30"], await service.GetSlotsAsync(doctorId, Tomorrow, Kintambo));
    }

    [Fact]
    public async Task A_booking_at_one_place_takes_that_time_everywhere()
    {
        var service = SlotTimingTests.Service(out var db);
        var doctorId = Guid.NewGuid();
        // Booked at 14:00 (a Kintambo time)
        await service.SetScheduleAsync(doctorId, MorningsAndAfternoons());
        db.Appointments.Add(new AppointmentSlot
        {
            Id = Guid.NewGuid(), DoctorId = doctorId, Status = AppointmentStatus.Confirmed,
            SlotStart = DateTime.SpecifyKind(Tomorrow.ToDateTime(new TimeOnly(14, 0)), DateTimeKind.Utc),
        });
        await db.SaveChangesAsync();

        Assert.Equal(["15:00"], await service.GetSlotsAsync(doctorId, Tomorrow, Kintambo));
        Assert.DoesNotContain("14:00", await service.GetSlotsAsync(doctorId, Tomorrow));
    }

    [Fact]
    public async Task The_doctor_cant_be_at_two_places_at_the_same_time()
    {
        var service = SlotTimingTests.Service(out var db);
        var doctorId = Guid.NewGuid();
        var hours = MorningsAndAfternoons();
        hours.Add(new ScheduleDayDto(DayOfWeekEnum.Wednesday, new TimeOnly(9, 30), new TimeOnly(11, 0), 30, Gombe));

        var result = await service.SetScheduleAsync(doctorId, hours);

        Assert.Equal(ScheduleSaveStatus.Overlap, result.Status);
        Assert.Equal(DayOfWeekEnum.Wednesday, result.Day);
        Assert.Equal(Ngaliema, result.OtherClinicId);
        Assert.Empty(db.Schedules);   // nothing half-saved
    }

    [Fact]
    public void Hours_that_only_touch_dont_overlap() =>
        Assert.Null(AvailabilityService.FirstOverlap([
            new ScheduleDayDto(DayOfWeekEnum.Monday, new TimeOnly(8, 0), new TimeOnly(12, 0), 30, Ngaliema),
            new ScheduleDayDto(DayOfWeekEnum.Monday, new TimeOnly(12, 0), new TimeOnly(16, 0), 30, Kintambo),
        ]));

    [Fact]
    public async Task An_assistant_replaces_only_their_establishments_hours()
    {
        var service = SlotTimingTests.Service(out var db);
        var doctorId = Guid.NewGuid();
        await service.SetScheduleAsync(doctorId, MorningsAndAfternoons());

        // The Kintambo assistant moves Monday afternoon to 15-17 and closes the other days there
        var result = await service.SetScheduleAsync(doctorId,
            [new ScheduleDayDto(DayOfWeekEnum.Monday, new TimeOnly(15, 0), new TimeOnly(17, 0), 60, Kintambo)],
            clinics: [Kintambo]);

        Assert.Equal(ScheduleSaveStatus.Success, result.Status);
        Assert.Equal(7, db.Schedules.Count(s => s.ClinicId == Ngaliema));   // Ngaliema untouched
        var kintambo = Assert.Single(db.Schedules, s => s.ClinicId == Kintambo);
        Assert.Equal(new TimeOnly(15, 0), kintambo.OpenTime);

        // They see their own place's hours only
        Assert.All(await service.GetScheduleAsync(doctorId, [Kintambo]), h => Assert.Equal(Kintambo, h.ClinicId));
    }

    [Fact]
    public async Task An_assistant_cant_set_hours_at_another_establishment()
    {
        var service = SlotTimingTests.Service(out var db);
        var doctorId = Guid.NewGuid();

        var result = await service.SetScheduleAsync(doctorId,
            [new ScheduleDayDto(DayOfWeekEnum.Monday, new TimeOnly(8, 0), new TimeOnly(9, 0), 30, Ngaliema)],
            clinics: [Kintambo]);

        Assert.Equal(ScheduleSaveStatus.NotYourClinic, result.Status);
        Assert.Empty(db.Schedules);
    }

    [Fact]
    public async Task An_assistant_only_blocks_times_worked_at_their_establishment()
    {
        var service = SlotTimingTests.Service(out _);
        var doctorId = Guid.NewGuid();
        await service.SetScheduleAsync(doctorId, MorningsAndAfternoons());
        DateTime At(int hour) => DateTime.SpecifyKind(Tomorrow.ToDateTime(new TimeOnly(hour, 0)), DateTimeKind.Utc);

        Assert.True(await service.AllWithinClinicsAsync(doctorId, [At(14), At(15)], [Kintambo]));
        Assert.False(await service.AllWithinClinicsAsync(doctorId, [At(8)], [Kintambo]));
    }
}
