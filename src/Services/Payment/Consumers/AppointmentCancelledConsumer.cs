using LandaDoc.Payment.Services;
using LandaDoc.Shared.Events;
using MassTransit;

namespace LandaDoc.Payment.Consumers;

// The patient or the doctor cancelled: refund what was paid as CancellationPolicy says, void an
// insurance claim, or close an unpaid booking's ledger (see CancellationRefunds)
public class AppointmentCancelledConsumer(CancellationRefunds refunds) : IConsumer<AppointmentCancelledEvent>
{
    public Task Consume(ConsumeContext<AppointmentCancelledEvent> ctx) =>
        refunds.HandleCancellationAsync(ctx.Message, ctx.CancellationToken);
}
