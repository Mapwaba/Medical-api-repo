using LandaDoc.Notification.Services;
using LandaDoc.Shared.Events;
using MassTransit;

namespace LandaDoc.Notification.Consumers;

// Sends the code of a forgotten-password request by email and, when the account has a phone, by
// SMS. Not saved as an in-app notification: the person can't sign in to see it anyway. One channel
// failing (no SendGrid/Twilio keys, bad number) doesn't stop the other.
public class PasswordResetRequestedConsumer(
    IEmailService email,
    ISmsService sms,
    ILogger<PasswordResetRequestedConsumer> log) : IConsumer<PasswordResetRequestedEvent>
{
    public async Task Consume(ConsumeContext<PasswordResetRequestedEvent> ctx)
    {
        var msg = ctx.Message;
        var sent = false;

        try
        {
            await email.SendAsync(msg.Email, "Votre code LandaDoc",
                $"Bonjour {msg.FirstName}, votre code pour choisir un nouveau mot de passe est {msg.Code}. " +
                $"Il est valable {msg.ValidMinutes} minutes. Si vous n'avez rien demandé, ignorez ce message : votre mot de passe ne change pas.");
            sent = true;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not email the password reset code to user {UserId}", msg.UserId);
        }

        if (!string.IsNullOrWhiteSpace(msg.Phone))
        {
            try
            {
                await sms.SendAsync(msg.Phone, $"LandaDoc: votre code est {msg.Code} (valable {msg.ValidMinutes} min). Ne le donnez à personne.");
                sent = true;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not text the password reset code to user {UserId}", msg.UserId);
            }
        }

        if (sent) log.LogInformation("Password reset code sent to user {UserId}", msg.UserId);
        else log.LogError("Password reset code for user {UserId} could not be sent by email or SMS", msg.UserId);
    }
}
