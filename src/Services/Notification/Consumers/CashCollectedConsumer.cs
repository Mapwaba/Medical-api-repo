using LandaDoc.Notification.Data;
using LandaDoc.Notification.Services;
using LandaDoc.Shared.Events;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Notification.Consumers;

// The doctor recorded the cash left to pay at the clinic as received: the patient side gets a
// receipt (and their open appointment page updates through the live notification)
public class CashCollectedConsumer(
    NotificationDbContext db,
    INotificationPublisher publisher) : IConsumer<CashCollectedEvent>
{
    public async Task Consume(ConsumeContext<CashCollectedEvent> ctx)
    {
        var msg = ctx.Message;

        var doctor = await db.UserContacts.FirstOrDefaultAsync(c => c.UserId == msg.DoctorId);
        var doctorName = doctor is null ? "votre médecin" : $"Dr {doctor.FirstName} {doctor.LastName}".Trim();
        // The date only: CollectedAt is UTC and the patient's zone isn't known here
        var when = msg.CollectedAt.ToString("dd/MM/yyyy");

        foreach (var r in await PatientSide.RecipientsAsync(db, msg.AppointmentId, msg.PatientId))
            await publisher.PublishAsync(r.UserId, "cash_collected", "Espèces reçues",
                r.Text($"{doctorName} a bien reçu vos {msg.Amount:0.00} $ en espèces le {when}. Votre consultation est entièrement payée."));
    }
}
