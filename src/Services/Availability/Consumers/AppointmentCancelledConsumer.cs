using LandaDoc.Availability.Services;
using LandaDoc.Shared.Events;
using MassTransit;

namespace LandaDoc.Availability.Consumers;

// A cancelled appointment frees its slot: drop that day's cached times so it shows as open again
public class AppointmentCancelledConsumer(IAvailabilityService avail) : IConsumer<AppointmentCancelledEvent>
{
    public Task Consume(ConsumeContext<AppointmentCancelledEvent> ctx) =>
        avail.InvalidateCacheAsync(ctx.Message.DoctorId, DateOnly.FromDateTime(ctx.Message.SlotStart));
}
