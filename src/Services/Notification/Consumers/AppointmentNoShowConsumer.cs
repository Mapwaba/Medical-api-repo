using LandaDoc.Notification.Data;
using LandaDoc.Notification.Services;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Notification.Consumers;

// The doctor marked that the patient didn't come: the patient side is told, and that nothing is
// refunded (the payment or cash deposit stays with the doctor)
public class AppointmentNoShowConsumer(
    NotificationDbContext db,
    INotificationPublisher publisher) : IConsumer<AppointmentNoShowEvent>
{
    public async Task Consume(ConsumeContext<AppointmentNoShowEvent> ctx)
    {
        var msg = ctx.Message;

        var projection = await db.AppointmentPendingProjections
            .FirstOrDefaultAsync(p => p.AppointmentId == msg.AppointmentId);
        if (projection is not null)
        {
            if (projection.Status == AppointmentStatus.NoShow) return;   // redelivered
            projection.Status = AppointmentStatus.NoShow;
            await db.SaveChangesAsync();
        }

        var doctor = await db.UserContacts.FirstOrDefaultAsync(c => c.UserId == msg.DoctorId);
        var doctorName = doctor is null ? "votre médecin" : $"Dr {doctor.FirstName} {doctor.LastName}".Trim();
        var when = msg.SlotStart.ToString("dd/MM/yyyy à HH:mm");

        foreach (var r in await PatientSide.RecipientsAsync(db, msg.AppointmentId, msg.PatientId))
            await publisher.PublishAsync(r.UserId, "appointment_no_show", "Rendez-vous manqué",
                r.Text($"Votre rendez-vous avec {doctorName} le {when} a été marqué comme manqué. Le paiement (ou l'acompte) n'est pas remboursé. Contactez le support si c'est une erreur."));
    }
}
