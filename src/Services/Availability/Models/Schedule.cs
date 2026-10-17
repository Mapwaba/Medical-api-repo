using LandaDoc.Shared.Models;

namespace LandaDoc.Availability.Models;

// A doctor's recurring weekly hours for one day of the week at one establishment.
public class Schedule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DoctorId { get; set; }
    // Where these hours are worked; null for hours set before each establishment had its own,
    // which are offered at all of the doctor's establishments
    public Guid? ClinicId { get; set; }
    public DayOfWeekEnum Day { get; set; }
    public TimeOnly OpenTime { get; set; }
    public TimeOnly CloseTime { get; set; }
    public int SlotMinutes { get; set; } = 30;
    // The zone OpenTime/CloseTime are in (the same on all of a doctor's days); see LocalClock
    public string TimeZone { get; set; } = LocalClock.DefaultTimeZone;
}
