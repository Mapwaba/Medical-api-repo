using LandaDoc.Notification.Hubs;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using MassTransit;
using Microsoft.AspNetCore.SignalR;

namespace LandaDoc.Notification.Consumers;

// Rings the bell of every admin signed in to the Admin website when a doctor's profile starts
// waiting for approval. Not saved as a notification: the bell's list is read from Admin's own
// pending doctors, so an admin who was away still sees everyone waiting when they sign in.
public class DoctorAwaitingApprovalConsumer(
    IHubContext<NotificationHub> hub,
    ILogger<DoctorAwaitingApprovalConsumer> log) : IConsumer<DoctorAwaitingApprovalEvent>
{
    public async Task Consume(ConsumeContext<DoctorAwaitingApprovalEvent> ctx)
    {
        var msg = ctx.Message;
        await hub.Clients.Group(NotificationHub.AdminsGroup).SendAsync("DoctorAwaitingApproval",
            new PendingDoctorDto(msg.DoctorProfileId, msg.FirstName, msg.LastName, msg.Specialty, msg.CreatedAt));
        log.LogInformation("Admins told that doctor profile {DoctorProfileId} awaits approval", msg.DoctorProfileId);
    }
}
