using LandaDoc.Notification.Data;
using LandaDoc.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Notification.Services;

// The reminders BookingCreatedConsumer schedules (day before, hour before) run through here, so
// an appointment cancelled (or expired unpaid) in the meantime doesn't get reminded
public class AppointmentReminders(NotificationDbContext db, INotificationPublisher publisher)
{
    public const string Type = "appointment_reminder";

    public async Task SendAsync(Guid appointmentId, Guid userId, string body)
    {
        var status = await db.AppointmentPendingProjections.AsNoTracking()
            .Where(p => p.AppointmentId == appointmentId)
            .Select(p => (AppointmentStatus?)p.Status)
            .FirstOrDefaultAsync();
        if (status is AppointmentStatus.Cancelled or AppointmentStatus.Completed) return;
        await publisher.PublishAsync(userId, Type, "Rappel de rendez-vous", body, null);
    }
}
