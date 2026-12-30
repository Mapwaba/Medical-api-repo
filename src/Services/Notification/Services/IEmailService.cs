namespace LandaDoc.Notification.Services;

public interface IEmailService
{
    // text is the plain version every mail client can show; html, when given, is the formatted one
    Task SendAsync(string to, string subject, string text, string? html = null);
}
