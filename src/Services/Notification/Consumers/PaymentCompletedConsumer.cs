using LandaDoc.Notification.Data;
using LandaDoc.Notification.Services;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Notification.Consumers;

// SMS/Email live here, not on booking — a receipt only makes sense once payment succeeds.
public class PaymentCompletedConsumer(
    NotificationDbContext db,
    INotificationPublisher publisher,
    IEmailService email,
    ISmsService sms) : IConsumer<PaymentCompletedEvent>
{
    public async Task Consume(ConsumeContext<PaymentCompletedEvent> ctx)
    {
        var msg = ctx.Message;

        var projection = await db.AppointmentPendingProjections
            .FirstOrDefaultAsync(p => p.AppointmentId == msg.AppointmentId);
        if (projection is null) return;

        // MassTransit redelivers on faults/restarts — skip if we already confirmed this one
        if (projection.Status == AppointmentStatus.Confirmed) return;

        projection.Status = AppointmentStatus.Confirmed;
        projection.PaidByInsurance = msg.Provider == PaymentProvider.Insurance;
        await db.SaveChangesAsync();

        var patientSide = await PatientSide.RecipientsAsync(db, msg.AppointmentId, msg.PatientId);
        foreach (var r in patientSide) await publisher.PushPendingCountAsync(r.UserId);
        await publisher.PushPendingCountAsync(msg.DoctorId);

        // Insurance: nothing was charged, so send "cover accepted" instead of a payment receipt
        if (msg.Provider == PaymentProvider.Insurance)
        {
            foreach (var r in patientSide) await NotifyClaimApprovedAsync(r);
            return;
        }

        await publisher.PublishAsync(msg.DoctorId, "payment_completed", "Paiement reçu",
            "Le paiement d'un rendez-vous a été reçu — le rendez-vous est confirmé.");
        foreach (var r in patientSide)
        {
            await publisher.PublishAsync(r.UserId, "payment_completed", "Paiement reçu",
                r.Text("Votre paiement a été reçu et votre rendez-vous est confirmé."));

            var contact = await db.UserContacts.FirstOrDefaultAsync(c => c.UserId == r.UserId);
            if (contact is null) continue;

            await email.SendAsync(contact.Email, "Paiement reçu",
                $"Bonjour {contact.FirstName}, " + Lower(r.Text($"Votre paiement pour le rendez-vous du {msg.OccurredAt:dd/MM/yyyy} a bien été reçu. Votre rendez-vous est confirmé.")));

            if (!string.IsNullOrWhiteSpace(contact.Phone))
                await sms.SendAsync(contact.Phone, "LandaDoc: " + Lower(r.Text("Paiement reçu, votre rendez-vous est confirmé.")));
        }
    }

    // The doctor accepted the patient's insurance: nothing was paid, so no receipt wording
    private async Task NotifyClaimApprovedAsync(PatientSide.Recipient r)
    {
        await publisher.PublishAsync(r.UserId, "insurance_claim_approved", "Prise en charge acceptée",
            r.Text("Le médecin a accepté votre assurance. Votre rendez-vous est confirmé."));

        var contact = await db.UserContacts.FirstOrDefaultAsync(c => c.UserId == r.UserId);
        if (contact is null) return;

        await email.SendAsync(contact.Email, "Prise en charge acceptée",
            $"Bonjour {contact.FirstName}, " + Lower(r.Text("Le médecin a accepté la prise en charge par votre assurance. Votre rendez-vous est confirmé.")));

        if (!string.IsNullOrWhiteSpace(contact.Phone))
            await sms.SendAsync(contact.Phone, "LandaDoc: " + Lower(r.Text("Prise en charge acceptée, votre rendez-vous est confirmé.")));
    }

    private static string Lower(string s) => char.ToLower(s[0]) + s[1..];
}
