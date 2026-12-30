using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using SendGrid;
using SendGrid.Helpers.Mail;

namespace LandaDoc.Notification.Services;

// Sends LandaDoc's emails through whichever provider is set up, chosen by configuration only:
//  - SMTP, when Email:Smtp:Host is set: the mailbox of LandaDoc's own domain (e.g. no-reply@<domain>
//    at OVH, Zoho, Google Workspace or Microsoft 365). Email:Smtp:Port (587 by default),
//    Email:Smtp:Username, Email:Smtp:Password; the connection is encrypted (STARTTLS on 587,
//    TLS from the start on 465).
//  - otherwise SendGrid, when SendGrid:ApiKey is set.
// The sender is Email:From (SendGrid:From as before when it's missing), shown as Email:FromName
// ("LandaDoc" by default). With neither provider set up, sending fails, so callers log it; in
// Development the email is written to the log instead, so registration codes can be tested locally.
public class EmailService(IConfiguration cfg, IHostEnvironment env, ILogger<EmailService> log) : IEmailService
{
    public async Task SendAsync(string to, string subject, string text, string? html = null)
    {
        var from = cfg["Email:From"] is { Length: > 0 } f ? f : cfg["SendGrid:From"];
        var fromName = cfg["Email:FromName"] is { Length: > 0 } n ? n : "LandaDoc";

        if (!string.IsNullOrWhiteSpace(cfg["Email:Smtp:Host"]))
            await SendBySmtpAsync(Required(from, "Email__From"), fromName, to, subject, text, html);
        else if (!string.IsNullOrWhiteSpace(cfg["SendGrid:ApiKey"]))
            await SendBySendGridAsync(Required(from, "Email__From"), fromName, to, subject, text, html);
        else if (env.IsDevelopment())
            log.LogWarning("No email provider set up: email to {To} not sent. Subject: {Subject}. Text: {Text}", to, subject, text);
        else
            throw new InvalidOperationException("No email provider is set up: set Email__Smtp__Host (with Email__From) or SendGrid__ApiKey");
    }

    private async Task SendBySmtpAsync(string from, string fromName, string to, string subject, string text, string? html)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(fromName, from));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        message.Body = new BodyBuilder { TextBody = text, HtmlBody = html }.ToMessageBody();

        var port = cfg.GetValue("Email:Smtp:Port", 587);
        using var smtp = new SmtpClient { Timeout = 30_000 };
        await smtp.ConnectAsync(cfg["Email:Smtp:Host"], port,
            port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls);
        if (!string.IsNullOrWhiteSpace(cfg["Email:Smtp:Username"]))
            await smtp.AuthenticateAsync(cfg["Email:Smtp:Username"], cfg["Email:Smtp:Password"]);
        await smtp.SendAsync(new MailKit.SendRequest(message));
        await smtp.DisconnectAsync(true);
    }

    private async Task SendBySendGridAsync(string from, string fromName, string to, string subject, string text, string? html)
    {
        var client = new SendGridClient(cfg["SendGrid:ApiKey"]);
        var msg = MailHelper.CreateSingleEmail(new EmailAddress(from, fromName), new EmailAddress(to), subject, text, html ?? text);
        var response = await client.SendEmailAsync(msg);
        // SendGrid answers instead of throwing: a refused email (bad key, unverified sender) must fail
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"SendGrid refused the email: {(int)response.StatusCode} {await response.Body.ReadAsStringAsync()}");
    }

    private static string Required(string? value, string setting) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{setting} (the sender address) isn't set") : value;
}
