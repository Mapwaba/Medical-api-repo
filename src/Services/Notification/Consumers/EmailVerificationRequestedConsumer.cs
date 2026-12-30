using System.Net;
using LandaDoc.Notification.Services;
using LandaDoc.Shared.Events;
using MassTransit;

namespace LandaDoc.Notification.Consumers;

// Emails the code someone registering needs to create their account, in the language of the
// website or app they used. Not saved as an in-app notification: there's no account yet. A failure
// is logged and not retried (the person can ask for a new code); logs name no address or code.
public class EmailVerificationRequestedConsumer(
    IEmailService email,
    ILogger<EmailVerificationRequestedConsumer> log) : IConsumer<EmailVerificationRequestedEvent>
{
    public async Task Consume(ConsumeContext<EmailVerificationRequestedEvent> ctx)
    {
        var msg = ctx.Message;
        var (subject, text, html) = Compose(msg);
        try
        {
            await email.SendAsync(msg.Email, subject, text, html);
            log.LogInformation("Registration email code sent");
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Could not email a registration code");
        }
    }

    public static (string Subject, string Text, string Html) Compose(EmailVerificationRequestedEvent msg)
    {
        var en = msg.Language == "en";
        var greeting = en
            ? (msg.FirstName is null ? "Hello," : $"Hello {msg.FirstName},")
            : (msg.FirstName is null ? "Bonjour," : $"Bonjour {msg.FirstName},");
        var subject = en ? $"{msg.Code} is your LandaDoc code" : $"{msg.Code} est votre code LandaDoc";
        var intro = en
            ? "To finish creating your LandaDoc account, enter this code:"
            : "Pour terminer la création de votre compte LandaDoc, saisissez ce code :";
        var validity = en
            ? $"It is valid for {msg.ValidMinutes} minutes. Never share it with anyone."
            : $"Il est valable {msg.ValidMinutes} minutes. Ne le communiquez à personne.";
        var ignore = en
            ? "If you didn't try to create an account, ignore this email: no account will be created."
            : "Si vous n'avez pas demandé à créer un compte, ignorez ce message : aucun compte ne sera créé.";

        var text = $"{greeting}\n\n{intro}\n\n{msg.Code}\n\n{validity}\n\n{ignore}\n\nLandaDoc";
        var html = $"""
            <div style="font-family:Arial,Helvetica,sans-serif;max-width:480px;margin:0 auto;color:#1f2937;line-height:1.5">
              <p style="font-size:20px;font-weight:bold;color:#0f766e;margin:0 0 16px">LandaDoc</p>
              <p>{WebUtility.HtmlEncode(greeting)}</p>
              <p>{WebUtility.HtmlEncode(intro)}</p>
              <p style="font-size:32px;font-weight:bold;letter-spacing:8px;margin:24px 0;color:#111827">{msg.Code}</p>
              <p>{WebUtility.HtmlEncode(validity)}</p>
              <p style="color:#6b7280;font-size:13px">{WebUtility.HtmlEncode(ignore)}</p>
            </div>
            """;
        return (subject, text, html);
    }
}
