using LandaDoc.Identity.Data;
using LandaDoc.Identity.Models;
using LandaDoc.Identity.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace LandaDoc.Identity.Tests;

// "Have you forgotten your password?": a 6-digit code by email/SMS, then a new password with it
public class PasswordResetTests
{
    private readonly IdentityDbContext _db = new(new DbContextOptionsBuilder<IdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPublishEndpoint _bus = Substitute.For<IPublishEndpoint>();
    private readonly PasswordService _hasher = new();

    private AuthService Service => new(_db, _hasher, Substitute.For<ITokenService>(), _bus);

    private User Add(UserRole role = UserRole.Patient, string email = "awa@mail.cd", bool active = true)
    {
        var user = new User
        {
            Email = email, PasswordHash = _hasher.Hash("old-password"), Role = role,
            FirstName = "Awa", LastName = "Kabila", Phone = "+243810000001", IsActive = active,
        };
        _db.Users.Add(user);
        _db.SaveChanges();
        return user;
    }

    // The code that was "sent" (the event the Notification service would receive)
    private string SentCode() =>
        _bus.ReceivedCalls()
            .Select(c => c.GetArguments()[0])
            .OfType<PasswordResetRequestedEvent>()
            .Last().Code;

    [Fact]
    public async Task The_code_sets_a_new_password_once_and_signs_out_every_session()
    {
        var user = Add();
        _db.RefreshTokens.Add(new RefreshToken { UserId = user.Id, TokenHash = "x", ExpiresAt = DateTime.UtcNow.AddDays(1) });
        _db.SaveChanges();

        Assert.Equal(PasswordResetRequestOutcome.CodeSent, await Service.RequestPasswordResetAsync(" AWA@mail.cd "));
        var code = SentCode();
        Assert.Matches(@"^\d{6}$", code);

        var result = await Service.ResetPasswordAsync(new ResetPasswordRequest("awa@mail.cd", code, "new-password"));

        Assert.Equal(AuthResultStatus.Success, result.Status);
        Assert.True(_hasher.Verify("new-password", _db.Users.Single().PasswordHash));
        Assert.True(_db.RefreshTokens.Single().IsRevoked);
        // Used: the same code doesn't work twice
        var again = await Service.ResetPasswordAsync(new ResetPasswordRequest("awa@mail.cd", code, "other-password"));
        Assert.Equal(AuthResultStatus.InvalidResetCode, again.Status);
    }

    [Fact]
    public async Task A_wrong_code_is_refused_and_five_wrong_guesses_burn_the_code()
    {
        Add();
        await Service.RequestPasswordResetAsync("awa@mail.cd");
        var code = SentCode();
        var wrong = code == "000000" ? "111111" : "000000";

        for (var i = 0; i < AuthService.ResetCodeMaxGuesses; i++)
            Assert.Equal(AuthResultStatus.InvalidResetCode,
                (await Service.ResetPasswordAsync(new ResetPasswordRequest("awa@mail.cd", wrong, "new-password"))).Status);

        var right = await Service.ResetPasswordAsync(new ResetPasswordRequest("awa@mail.cd", code, "new-password"));
        Assert.Equal(AuthResultStatus.InvalidResetCode, right.Status);
        Assert.True(_hasher.Verify("old-password", _db.Users.Single().PasswordHash));
    }

    [Fact]
    public async Task An_expired_code_is_refused()
    {
        Add();
        await Service.RequestPasswordResetAsync("awa@mail.cd");
        _db.PasswordResetCodes.Single().ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        _db.SaveChanges();

        var result = await Service.ResetPasswordAsync(new ResetPasswordRequest("awa@mail.cd", SentCode(), "new-password"));

        Assert.Equal(AuthResultStatus.InvalidResetCode, result.Status);
    }

    [Fact]
    public async Task Only_the_newest_code_works()
    {
        Add();
        await Service.RequestPasswordResetAsync("awa@mail.cd");
        var first = SentCode();
        // Pretend the first was asked for two minutes ago, so a new one may be sent
        _db.PasswordResetCodes.Single().CreatedAt = DateTime.UtcNow.AddMinutes(-2);
        _db.SaveChanges();
        await Service.RequestPasswordResetAsync("awa@mail.cd");
        var second = SentCode();

        if (first != second)
            Assert.Equal(AuthResultStatus.InvalidResetCode,
                (await Service.ResetPasswordAsync(new ResetPasswordRequest("awa@mail.cd", first, "new-password"))).Status);
        Assert.Equal(AuthResultStatus.Success,
            (await Service.ResetPasswordAsync(new ResetPasswordRequest("awa@mail.cd", second, "new-password"))).Status);
    }

    [Fact]
    public async Task A_second_code_within_a_minute_is_not_sent()
    {
        Add();
        await Service.RequestPasswordResetAsync("awa@mail.cd");

        Assert.Equal(PasswordResetRequestOutcome.TooSoon, await Service.RequestPasswordResetAsync("awa@mail.cd"));
        Assert.Single(_db.PasswordResetCodes);
    }

    [Fact]
    public async Task Unknown_emails_inactive_accounts_and_admins_get_no_code()
    {
        Add(UserRole.Admin, "admin@landadoc.cd");
        Add(UserRole.Patient, "gone@mail.cd", active: false);

        Assert.Equal(PasswordResetRequestOutcome.UnknownEmail, await Service.RequestPasswordResetAsync("nobody@mail.cd"));
        Assert.Equal(PasswordResetRequestOutcome.NotAllowed, await Service.RequestPasswordResetAsync("admin@landadoc.cd"));
        Assert.Equal(PasswordResetRequestOutcome.NotAllowed, await Service.RequestPasswordResetAsync("gone@mail.cd"));
        Assert.Empty(_db.PasswordResetCodes);
        Assert.Empty(_bus.ReceivedCalls());
    }

    [Fact]
    public async Task A_doctors_new_password_must_follow_the_password_rules_and_the_code_still_works()
    {
        Add(UserRole.Doctor, "dr.mbala@mail.cd");
        await Service.RequestPasswordResetAsync("dr.mbala@mail.cd");
        var code = SentCode();

        var weak = await Service.ResetPasswordAsync(new ResetPasswordRequest("dr.mbala@mail.cd", code, "password"));
        Assert.Equal(AuthResultStatus.WeakPassword, weak.Status);

        var strong = await Service.ResetPasswordAsync(new ResetPasswordRequest("dr.mbala@mail.cd", code, "Kin#Sante27"));
        Assert.Equal(AuthResultStatus.Success, strong.Status);
    }
}
