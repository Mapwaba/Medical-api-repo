using System.Security.Cryptography;
using System.Text;
using LandaDoc.Identity.Data;
using LandaDoc.Identity.Models;
using LandaDoc.Shared.Contact;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Identity.Services;

// What became of a request for a registration code (POST api/auth/email-code)
public enum EmailCodeRequestOutcome
{
    CodeSent,
    InvalidEmail,        // not an address mail can be sent to
    AlreadyRegistered,   // an account already uses this email: registering would fail anyway
    TooSoon,             // a code was sent less than a minute ago, or too many this hour
}

// The 6-digit code that proves an email address belongs to the person registering with it. It's
// asked for before the account exists, so it's tied to the address. Same rules as the forgotten-
// password code: valid ValidMinutes, MaxGuesses wrong tries, one a minute and PerHour an hour per
// address, only the newest works, and only its hash is kept.
public class EmailCodes(IdentityDbContext db, IPublishEndpoint bus)
{
    public const int ValidMinutes = 15;
    public const int MaxGuesses = 5;
    private static readonly TimeSpan ResendDelay = TimeSpan.FromMinutes(1);
    private const int PerHour = 5;

    public async Task<EmailCodeRequestOutcome> RequestAsync(EmailCodeRequest req)
    {
        if (!EmailAddresses.IsValid(req.Email)) return EmailCodeRequestOutcome.InvalidEmail;
        var email = AccountUniqueness.NormalizeEmail(req.Email);
        if (await db.Users.AnyAsync(u => u.Email.ToLower() == email))
            return EmailCodeRequestOutcome.AlreadyRegistered;

        var now = DateTime.UtcNow;
        var recent = await db.EmailVerificationCodes
            .Where(c => c.Email == email && c.CreatedAt > now.AddHours(-1))
            .Select(c => c.CreatedAt)
            .ToListAsync();
        if (recent.Count >= PerHour || recent.Any(t => t > now - ResendDelay))
            return EmailCodeRequestOutcome.TooSoon;

        // Only the newest code works
        var older = await db.EmailVerificationCodes.Where(c => c.Email == email && c.UsedAt == null).ToListAsync();
        foreach (var c in older) c.UsedAt = now;

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        db.EmailVerificationCodes.Add(new EmailVerificationCode
        {
            Email = email,
            CodeHash = Hash(email, code),
            ExpiresAt = now.AddMinutes(ValidMinutes),
            CreatedAt = now,
        });
        await db.SaveChangesAsync();

        // After the save, like every event: Notification emails the code
        await bus.Publish(new EmailVerificationRequestedEvent(
            Email: req.Email.Trim(),
            FirstName: string.IsNullOrWhiteSpace(req.FirstName) ? null : req.FirstName.Trim(),
            Code: code,
            ValidMinutes: ValidMinutes,
            Language: string.Equals(req.Language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "fr",
            OccurredAt: now));
        return EmailCodeRequestOutcome.CodeSent;
    }

    // True when code is the newest, unexpired code for the address. It's then marked used, and the
    // caller's next SaveChanges records that together with the new account, so a code creates one
    // account at most. A wrong code counts as a guess and is saved at once, so call this before
    // adding anything else to the context.
    public async Task<bool> CheckAsync(string emailAddress, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        var email = AccountUniqueness.NormalizeEmail(emailAddress);
        var now = DateTime.UtcNow;
        var entry = await db.EmailVerificationCodes
            .Where(c => c.Email == email && c.UsedAt == null && c.ExpiresAt > now)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync();
        if (entry is null || entry.FailedAttempts >= MaxGuesses) return false;

        var given = Encoding.UTF8.GetBytes(Hash(email, code.Trim()));
        if (!CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(entry.CodeHash)))
        {
            entry.FailedAttempts++;
            await db.SaveChangesAsync();
            return false;
        }

        entry.UsedAt = now;
        return true;
    }

    private static string Hash(string email, string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{email}:{code}")));
}
