using System.Globalization;
using LandaDoc.Notification.Data;
using LandaDoc.Notification.Services;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Notification.Consumers;

// The money from a cancellation is on its way back to the patient side
public class RefundCompletedConsumer(
    NotificationDbContext db,
    INotificationPublisher publisher,
    IEmailService email,
    ISmsService sms) : IConsumer<RefundCompletedEvent>
{
    public async Task Consume(ConsumeContext<RefundCompletedEvent> ctx)
    {
        var msg = ctx.Message;
        var amount = msg.Amount.ToString("0.##", CultureInfo.InvariantCulture) + " $";
        var where = msg.Provider is PaymentProvider.Stripe or PaymentProvider.MakutaCard
            ? "sur votre carte (quelques jours selon votre banque)"
            : "sur votre compte Mobile Money";

        foreach (var r in await PatientSide.RecipientsAsync(db, msg.AppointmentId, msg.PatientId))
        {
            var text = r.Text($"Votre remboursement de {amount} a été envoyé {where}.");
            await publisher.PublishAsync(r.UserId, "refund_completed", "Remboursement envoyé", text);

            var contact = await db.UserContacts.FirstOrDefaultAsync(c => c.UserId == r.UserId);
            if (contact is null) continue;
            await email.SendAsync(contact.Email, "Remboursement envoyé", $"Bonjour {contact.FirstName}, {char.ToLower(text[0])}{text[1..]}");
            if (!string.IsNullOrWhiteSpace(contact.Phone))
                await sms.SendAsync(contact.Phone, $"LandaDoc: remboursement de {amount} envoyé.");
        }
    }
}
