using LandaDoc.Shared.Events;
using MassTransit;

namespace LandaDoc.Appointment.Consumers;

// A payment attempt failed (wrong PIN, prompt refused, not enough money, card declined…). The
// booking is kept (decided 2026-11-26): the patient can try again, with another number, operator
// or card, until the time to pay runs out; then PendingPaymentExpiryService releases it as usual.
public class PaymentFailedConsumer(ILogger<PaymentFailedConsumer> log) : IConsumer<PaymentFailedEvent>
{
    public Task Consume(ConsumeContext<PaymentFailedEvent> context)
    {
        log.LogInformation("Payment attempt failed for appointment {AppointmentId} ({Reason}); booking kept until its time to pay runs out",
            context.Message.AppointmentId, context.Message.Reason ?? "no reason given");
        return Task.CompletedTask;
    }
}
