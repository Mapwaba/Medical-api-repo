using LandaDoc.Appointment.Data;
using LandaDoc.Appointment.Services;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Appointment.Consumers;

// The patient started paying (Makuta accepted the prompt or opened the card page): the unpaid
// booking is kept at least until the event's HoldUntil, so the expiry sweep doesn't release it while
// the patient confirms. Never shortens the time to pay, and never past the slot itself.
public class PaymentStartedConsumer(AppointmentDbContext db, IConfiguration cfg, ILogger<PaymentStartedConsumer> log) : IConsumer<PaymentStartedEvent>
{
    public async Task Consume(ConsumeContext<PaymentStartedEvent> context)
    {
        var msg = context.Message;
        var appt = await db.Appointments.FirstOrDefaultAsync(a => a.Id == msg.AppointmentId);
        if (appt is null || appt.Status != AppointmentStatus.Pending || appt.AwaitingInsuranceReview) return;

        // When it would expire otherwise (same rule as PendingPaymentExpiryService)
        var dueAt = appt.PaymentDueAt ?? BookingHold.NotPastSlot(cfg,
            appt.CreatedAt.AddMinutes(cfg.GetValue("Booking:UnpaidExpiryMinutes", BookingHold.DefaultUnpaidMinutes)), appt.SlotStart);
        var holdUntil = BookingHold.NotPastSlot(cfg, msg.HoldUntil, appt.SlotStart);
        if (holdUntil <= dueAt) return;

        appt.PaymentDueAt = holdUntil;
        appt.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        log.LogInformation("Appointment {AppointmentId} held until {HoldUntil}: payment in progress", appt.Id, holdUntil);
    }
}
