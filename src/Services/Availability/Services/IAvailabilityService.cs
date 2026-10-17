using LandaDoc.Shared.DTOs;

namespace LandaDoc.Availability.Services;

public interface IAvailabilityService
{
    // With a clinic: only the times the doctor works at that establishment
    Task<List<string>> GetSlotsAsync(Guid doctorId, DateOnly date, Guid? clinicId = null);
    Task<SlotsResponse> GetSlotsWithZoneAsync(Guid doctorId, DateOnly date, Guid? clinicId = null);
    Task<SlotRangeResponse> GetSlotRangeAsync(Guid doctorId, DateOnly from, int days, Guid? clinicId = null);
    Task<List<BlockedSlotDto>> GetBlockedAsync(Guid doctorId, DateOnly from, int days);
    // How many slots were newly blocked / unblocked (repeats are ignored)
    Task<int> BlockAsync(Guid doctorId, IEnumerable<DateTime> slotStarts, string? reason);
    Task<int> UnblockAsync(Guid doctorId, IEnumerable<DateTime> slotStarts);
    Task<bool> AllWithinClinicsAsync(Guid doctorId, IEnumerable<DateTime> slotStarts, IReadOnlyList<Guid> clinics);
    Task InvalidateCacheAsync(Guid doctorId, DateOnly date);
    // `clinics`: an assistant limited to those establishments (null = all of the doctor's)
    Task<List<ScheduleDayDto>> GetScheduleAsync(Guid doctorId, IReadOnlyList<Guid>? clinics = null);
    Task<ScheduleSaveResult> SetScheduleAsync(Guid doctorId, List<ScheduleDayDto> days, string? timeZone = null,
        IReadOnlyList<Guid>? clinics = null);
}
