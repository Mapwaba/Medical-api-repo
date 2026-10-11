using LandaDoc.Appointment.Data;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Appointment.Consumers;

public class PaymentFailedConsumer(AppointmentDbContext db, ILogger<PaymentFailedConsumer> log) : IConsumer<PaymentFailedEvent>
{
    public async Task Consume(ConsumeContext<PaymentFailedEvent> context)
    {
        var appt = await db.Appointments
            .FirstOrDefaultAsync(a => a.Id == context.Message.AppointmentId);
        // A failed prompt can't undo a visit that was paid another way or already happened
        if (appt is null || appt.Status is AppointmentStatus.Confirmed or AppointmentStatus.Completed or AppointmentStatus.Cancelled) return;

        appt.Status = AppointmentStatus.Cancelled;
        appt.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        log.LogInformation("Appointment {AppointmentId} cancelled: payment failed ({Reason})", appt.Id, context.Message.Reason ?? "no reason given");
    }
}
