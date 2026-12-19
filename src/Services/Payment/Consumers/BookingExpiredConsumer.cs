using LandaDoc.Payment.Data;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Consumers;

// The booking's grace period lapsed unpaid (Appointment's expiry sweep) — close out the
// ledger the same way a failed payment webhook would, so payment history reflects why.
public class BookingExpiredConsumer(PaymentDbContext db, ILogger<BookingExpiredConsumer> log) : IConsumer<BookingExpiredEvent>
{
    public async Task Consume(ConsumeContext<BookingExpiredEvent> ctx)
    {
        var msg = ctx.Message;
        var payment = await db.Payments
            .Where(p => p.AppointmentId == msg.AppointmentId)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync();

        // MassTransit redelivers on faults/restarts — only a booking still waiting for payment
        // (Pending, or after failed attempts) is ours to close.
        if (payment is null || !Services.CancellationRefunds.AwaitingPayment(payment)) return;

        // Insert a new Failed row (immutable ledger — no updates), marked like a cancellation before
        // payment: a new payment for this booking is then refused, and one already on its way (a
        // prompt approved late) is refunded in full when it completes (CancellationRefunds).
        db.Payments.Add(new Models.Payment
        {
            AppointmentId = payment.AppointmentId,
            DoctorId = payment.DoctorId,
            PatientId = payment.PatientId,
            BookedByUserId = payment.BookedByUserId,
            GrossAmount = payment.GrossAmount,
            PlatformFee = payment.PlatformFee,
            NetAmount = payment.NetAmount,
            Status = PaymentStatus.Failed,
            ProviderRef = Services.CancellationRefunds.CancelledRef(payment.AppointmentId),
        });
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return;   // the booking was already closed (cancelled): the marker is there
        }
        log.LogInformation("Payment for appointment {AppointmentId} closed as failed: booking expired unpaid", payment.AppointmentId);
    }
}
