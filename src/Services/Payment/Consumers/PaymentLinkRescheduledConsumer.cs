using LandaDoc.Payment.Data;
using LandaDoc.Shared.Events;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Payment.Consumers;

// A booking with a payment link was moved: the link's public page shows the new time
public class PaymentLinkRescheduledConsumer(PaymentDbContext db) : IConsumer<AppointmentRescheduledEvent>
{
    public async Task Consume(ConsumeContext<AppointmentRescheduledEvent> context)
    {
        var msg = context.Message;
        var link = await db.PaymentLinks.FirstOrDefaultAsync(l => l.AppointmentId == msg.AppointmentId);
        if (link is null || link.SlotStart == msg.NewSlotStart) return;
        link.SlotStart = msg.NewSlotStart;
        await db.SaveChangesAsync();
    }
}
