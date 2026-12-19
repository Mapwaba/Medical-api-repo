using LandaDoc.Notification.Data;
using LandaDoc.Notification.Services;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Notification.Consumers;

// Tells the other side that an appointment was cancelled, and the patient side what happens to
// their money (CancellationPolicy): the refund itself is announced by RefundCompletedConsumer
// once it's on its way. The one who cancelled gets an in-app note too, as a record.
public class AppointmentCancelledConsumer(
    NotificationDbContext db,
    INotificationPublisher publisher,
    IEmailService email,
    ISmsService sms) : IConsumer<AppointmentCancelledEvent>
{
    private const string Type = "appointment_cancelled";

    public async Task Consume(ConsumeContext<AppointmentCancelledEvent> ctx)
    {
        var msg = ctx.Message;

        var projection = await db.AppointmentPendingProjections
            .FirstOrDefaultAsync(p => p.AppointmentId == msg.AppointmentId);
        // MassTransit redelivers on faults/restarts — skip if we already handled this cancellation
        if (projection?.Status == AppointmentStatus.Cancelled) return;
        var byInsurance = projection?.PaidByInsurance == true;
        if (projection is not null)
        {
            projection.Status = AppointmentStatus.Cancelled;
            await db.SaveChangesAsync();
        }

        var doctor = await db.UserContacts.FirstOrDefaultAsync(c => c.UserId == msg.DoctorId);
        var doctorName = doctor is null ? "votre médecin" : $"Dr {doctor.FirstName} {doctor.LastName}".Trim();
        var patient = await db.UserContacts.FirstOrDefaultAsync(c => c.UserId == msg.PatientId);
        var patientName = patient is not null ? $"{patient.FirstName} {patient.LastName}".Trim()
            : projection?.PatientName ?? "Un patient";
        var when = $"{msg.SlotStart:dd/MM/yyyy} à {msg.SlotStart:HH:mm}";
        var reason = string.IsNullOrWhiteSpace(msg.Reason) ? "" : $" Motif : {msg.Reason.Trim()}";
        var money = MoneyLine(msg, byInsurance);

        var patientSide = await PatientSide.RecipientsAsync(db, msg.AppointmentId, msg.PatientId);
        foreach (var r in patientSide) await publisher.PushPendingCountAsync(r.UserId);
        await publisher.PushPendingCountAsync(msg.DoctorId);

        if (msg.CancelledBy == CancelledBy.Doctor)
        {
            await publisher.PublishAsync(msg.DoctorId, Type, "Rendez-vous annulé",
                $"Vous avez annulé le RDV de {patientName} du {when}. Le patient récupère la totalité du prix de la consultation.");
            foreach (var r in patientSide)
                await TellPatientSideAsync(r, $"{doctorName} a annulé votre rendez-vous du {when}.{reason}{money}", lowerFirst: false);
        }
        else
        {
            await publisher.PublishAsync(msg.DoctorId, Type, "Rendez-vous annulé",
                $"{patientName} a annulé son RDV du {when}. Le créneau est de nouveau libre.{reason}");
            if (doctor is not null)
                await email.SendAsync(doctor.Email, "Rendez-vous annulé",
                    $"Bonjour {doctor.FirstName}, {patientName} a annulé son rendez-vous du {when}. Le créneau est de nouveau libre.{reason}");
            foreach (var r in patientSide)
                await TellPatientSideAsync(r, $"Votre rendez-vous du {when} avec {doctorName} est annulé.{money}");
        }
    }

    // What happens to what was paid, in the patient's words
    private static string MoneyLine(AppointmentCancelledEvent msg, bool byInsurance) =>
        !msg.WasPaid ? ""
        : byInsurance ? " Votre assurance ne sera pas facturée."
        : msg.RefundPercent >= 100 ? " Le prix de la consultation vous sera remboursé intégralement (les frais de paiement ne sont pas remboursés)."
        : msg.RefundPercent > 0 ? $" Annulé entre {CancellationPolicy.FullRefundFrom.TotalHours:0} h et {CancellationPolicy.HalfRefundFrom.TotalHours:0} h avant : {msg.RefundPercent} % du prix de la consultation vous sera remboursé (les frais de paiement ne sont pas remboursés)."
        : $" Annulé moins de {CancellationPolicy.HalfRefundFrom.TotalHours:0} h avant : pas de remboursement.";

    private async Task TellPatientSideAsync(PatientSide.Recipient r, string body, bool lowerFirst = true)
    {
        var text = r.Text(body, lowerFirst);
        await publisher.PublishAsync(r.UserId, Type, "Rendez-vous annulé", text);

        var contact = await db.UserContacts.FirstOrDefaultAsync(c => c.UserId == r.UserId);
        if (contact is null) return;
        await email.SendAsync(contact.Email, "Rendez-vous annulé", $"Bonjour {contact.FirstName}, {text}");
        if (!string.IsNullOrWhiteSpace(contact.Phone))
            await sms.SendAsync(contact.Phone, $"LandaDoc: {text}");
    }
}
