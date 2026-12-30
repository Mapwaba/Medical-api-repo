using System.Text.Json;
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
//  - DEMO-ONLY-FORMSUBMIT (search this tag to remove it all once SendGrid or Brevo is set up: this comment, the
//    IHttpClientFactory parameter, the FormSubmit branch and methods below, and the "FormSubmit"
//    HttpClient in Program.cs; then delete Email__FormSubmit__Inbox on Railway)
//    otherwise, FOR THE DEMO ONLY, FormSubmit (formsubmit.co) when Email:FormSubmit:Inbox is set (an
//    email address, or the random alias FormSubmit gives it once activated). FormSubmit is made for
//    contact forms: each message goes to that inbox, and reaches the person only as a copy (_cc).
//    So the inbox owner gets every code, the email comes from FormSubmit in its own layout, and the
//    person's address passes through a third party. The first message makes FormSubmit email the
//    inbox an activation link; nothing is delivered until it's clicked. Never use it for real users.
// The sender is Email:From (SendGrid:From as before when it's missing), shown as Email:FromName
// ("LandaDoc" by default). With neither provider set up, sending fails, so callers log it; in
// Development the email is written to the log instead, so registration codes can be tested locally.
// DEMO-ONLY-FORMSUBMIT: the IHttpClientFactory parameter is only for FormSubmit
public class EmailService(IConfiguration cfg, IHostEnvironment env, IHttpClientFactory http, ILogger<EmailService> log) : IEmailService
{
    public async Task SendAsync(string to, string subject, string text, string? html = null)
    {
        var from = cfg["Email:From"] is { Length: > 0 } f ? f : cfg["SendGrid:From"];
        var fromName = cfg["Email:FromName"] is { Length: > 0 } n ? n : "LandaDoc";

        if (!string.IsNullOrWhiteSpace(cfg["Email:Smtp:Host"]))
            await SendBySmtpAsync(Required(from, "Email__From"), fromName, to, subject, text, html);
        else if (!string.IsNullOrWhiteSpace(cfg["SendGrid:ApiKey"]))
            await SendBySendGridAsync(Required(from, "Email__From"), fromName, to, subject, text, html);
        else if (!string.IsNullOrWhiteSpace(cfg["Email:FormSubmit:Inbox"]))   // DEMO-ONLY-FORMSUBMIT
            await SendByFormSubmitAsync(cfg["Email:FormSubmit:Inbox"]!.Trim(), to, subject, text);
        else if (env.IsDevelopment())
            log.LogWarning("No email provider set up: email to {To} not sent. Subject: {Subject}. Text: {Text}", to, subject, text);
        else
            throw new InvalidOperationException("No email provider is set up: set Email__Smtp__Host (with Email__From) or SendGrid__ApiKey (or, for the demo, Email__FormSubmit__Inbox)");   // DEMO-ONLY-FORMSUBMIT: drop the parenthesis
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

    // ── DEMO-ONLY-FORMSUBMIT start ──
    // FormSubmit's AJAX endpoint answers {"success":"true"|"false","message":"…"}. It wants a page
    // address as Referer (it refuses requests that don't come from a web page), so the Patient
    // website's is sent (Email:FormSubmit:Referer).
    private async Task SendByFormSubmitAsync(string inbox, string to, string subject, string text)
    {
        log.LogWarning("Email sent through FormSubmit: for testing only, the FormSubmit inbox gets a copy");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://formsubmit.co/ajax/{Uri.EscapeDataString(inbox).Replace("%40", "@")}")
        {
            // A body of known length: sent in chunks (JsonContent), FormSubmit waits and times out
            Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["_subject"] = subject,
                ["_cc"] = to,
                ["_template"] = "box",
                ["_captcha"] = "false",
                ["message"] = text,
            }), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = new Uri(cfg["Email:FormSubmit:Referer"] is { Length: > 0 } r ? r : "https://landadoc-patient.vercel.app/");

        using var response = await http.CreateClient("FormSubmit").SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode || !FormSubmitAccepted(body))
            throw new InvalidOperationException($"FormSubmit refused the email: {(int)response.StatusCode} {body}");
    }

    public static bool FormSubmitAccepted(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("success", out var s)
                && (s.ValueKind == JsonValueKind.True || string.Equals(s.ToString(), "true", StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException) { return false; }
    }
    // ── DEMO-ONLY-FORMSUBMIT end ──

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
