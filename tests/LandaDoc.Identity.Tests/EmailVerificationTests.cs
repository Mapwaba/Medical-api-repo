using LandaDoc.Identity.Data;
using LandaDoc.Identity.Models;
using LandaDoc.Identity.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace LandaDoc.Identity.Tests;

// Registering needs the 6-digit code emailed to the address first (POST api/auth/email-code)
public class EmailVerificationTests
{
    private readonly IdentityDbContext _db = new(new DbContextOptionsBuilder<IdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPublishEndpoint _bus = Substitute.For<IPublishEndpoint>();
    private readonly ITokenService _tokens = Substitute.For<ITokenService>();

    public EmailVerificationTests()
    {
        _tokens.GenerateRefreshToken().Returns(_ => Guid.NewGuid().ToString());
        _tokens.HashRefreshToken(Arg.Any<string>()).Returns(c => "hash-" + c.Arg<string>());
        _tokens.GenerateAccessToken(default, default!, default!).ReturnsForAnyArgs("access");
    }

    private EmailCodes Codes => new(_db, _bus);

    private AuthService Auth(bool required = true) => new(_db, new PasswordService(), _tokens, _bus,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmailVerification:Required"] = required ? "true" : "false",
        }).Build());

    private EmailVerificationRequestedEvent Sent() =>
        _bus.ReceivedCalls().Select(c => c.GetArguments()[0]).OfType<EmailVerificationRequestedEvent>().Last();

    private static RegisterPatientRequest Patient(string? code, string email = "awa@mail.cd", string phone = "+243810000001") =>
        new(email, "a-good-password", "Awa", "Kabila", phone, null, null, Country: "CD", EmailCode: code);

    [Fact]
    public async Task The_emailed_code_creates_the_account_once_and_marks_the_email_verified()
    {
        Assert.Equal(EmailCodeRequestOutcome.CodeSent,
            await Codes.RequestAsync(new EmailCodeRequest(" Awa@Mail.cd ", "Awa", "en")));
        var sent = Sent();
        Assert.Matches(@"^\d{6}$", sent.Code);
        Assert.Equal("Awa@Mail.cd", sent.Email);
        Assert.Equal("en", sent.Language);
        Assert.Equal(EmailCodes.ValidMinutes, sent.ValidMinutes);

        var result = await Auth().RegisterPatientAsync(Patient(sent.Code));

        Assert.Equal(AuthResultStatus.Success, result.Status);
        Assert.NotNull(_db.Users.Single().EmailVerifiedAt);
        Assert.NotNull(_db.EmailVerificationCodes.Single().UsedAt);
        // Only a hash is stored, never the code itself
        Assert.DoesNotContain(sent.Code, _db.EmailVerificationCodes.Single().CodeHash);
    }

    [Fact]
    public async Task Registering_without_a_code_or_with_a_wrong_one_is_refused_and_creates_nothing()
    {
        await Codes.RequestAsync(new EmailCodeRequest("awa@mail.cd"));
        var wrong = Sent().Code == "000000" ? "111111" : "000000";

        Assert.Equal(AuthResultStatus.InvalidEmailCode, (await Auth().RegisterPatientAsync(Patient(null))).Status);
        Assert.Equal(AuthResultStatus.InvalidEmailCode, (await Auth().RegisterPatientAsync(Patient(wrong))).Status);
        Assert.Empty(_db.Users);
        Assert.Equal(1, _db.EmailVerificationCodes.Single().FailedAttempts);
    }

    [Fact]
    public async Task Five_wrong_guesses_burn_the_code()
    {
        await Codes.RequestAsync(new EmailCodeRequest("awa@mail.cd"));
        var code = Sent().Code;
        var wrong = code == "000000" ? "111111" : "000000";

        for (var i = 0; i < EmailCodes.MaxGuesses; i++)
            Assert.Equal(AuthResultStatus.InvalidEmailCode, (await Auth().RegisterPatientAsync(Patient(wrong))).Status);

        Assert.Equal(AuthResultStatus.InvalidEmailCode, (await Auth().RegisterPatientAsync(Patient(code))).Status);
        Assert.Empty(_db.Users);
    }

    [Fact]
    public async Task A_code_works_only_for_the_address_it_was_sent_to()
    {
        await Codes.RequestAsync(new EmailCodeRequest("awa@mail.cd"));

        var result = await Auth().RegisterPatientAsync(Patient(Sent().Code, email: "other@mail.cd"));

        Assert.Equal(AuthResultStatus.InvalidEmailCode, result.Status);
    }

    [Fact]
    public async Task An_expired_code_is_refused()
    {
        await Codes.RequestAsync(new EmailCodeRequest("awa@mail.cd"));
        _db.EmailVerificationCodes.Single().ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        _db.SaveChanges();

        Assert.Equal(AuthResultStatus.InvalidEmailCode, (await Auth().RegisterPatientAsync(Patient(Sent().Code))).Status);
    }

    [Fact]
    public async Task Another_refusal_leaves_the_code_usable_for_the_corrected_form()
    {
        _db.Users.Add(new User { Email = "taken@mail.cd", PasswordHash = "x", Phone = "+243810000001", FirstName = "Jo", LastName = "Mbala" });
        _db.SaveChanges();
        await Codes.RequestAsync(new EmailCodeRequest("awa@mail.cd"));
        var code = Sent().Code;

        // Phone already used by another account: the code isn't spent
        Assert.Equal(AuthResultStatus.PhoneAlreadyRegistered, (await Auth().RegisterPatientAsync(Patient(code))).Status);
        Assert.Equal(AuthResultStatus.Success, (await Auth().RegisterPatientAsync(Patient(code, phone: "+243810000002"))).Status);
    }

    [Fact]
    public async Task Doctors_need_the_code_too()
    {
        var doctor = new RegisterDoctorRequest("dr@mail.cd", "Very-Str0ng-Passw0rd!", "Jean", "Lukusa", "+243810000003", Country: "CD");

        Assert.Equal(AuthResultStatus.InvalidEmailCode, (await Auth().RegisterDoctorAsync(doctor)).Status);

        await Codes.RequestAsync(new EmailCodeRequest("dr@mail.cd"));
        var result = await Auth().RegisterDoctorAsync(doctor with { EmailCode = Sent().Code });
        Assert.Equal(AuthResultStatus.Success, result.Status);
        Assert.NotNull(_db.Users.Single().EmailVerifiedAt);
    }

    [Fact]
    public async Task No_code_is_sent_for_an_address_that_already_has_an_account_or_a_malformed_one()
    {
        _db.Users.Add(new User { Email = "Awa@mail.cd", PasswordHash = "x" });
        _db.SaveChanges();

        Assert.Equal(EmailCodeRequestOutcome.AlreadyRegistered, await Codes.RequestAsync(new EmailCodeRequest("awa@MAIL.cd")));
        Assert.Equal(EmailCodeRequestOutcome.InvalidEmail, await Codes.RequestAsync(new EmailCodeRequest("not-an-email")));
        Assert.Empty(_bus.ReceivedCalls());
    }

    [Fact]
    public async Task One_code_a_minute_and_only_the_newest_works()
    {
        await Codes.RequestAsync(new EmailCodeRequest("awa@mail.cd"));
        var first = Sent().Code;
        Assert.Equal(EmailCodeRequestOutcome.TooSoon, await Codes.RequestAsync(new EmailCodeRequest("awa@mail.cd")));

        // A minute later a new code replaces the first
        foreach (var c in _db.EmailVerificationCodes) c.CreatedAt = c.CreatedAt.AddMinutes(-2);
        _db.SaveChanges();
        Assert.Equal(EmailCodeRequestOutcome.CodeSent, await Codes.RequestAsync(new EmailCodeRequest("awa@mail.cd")));
        var second = Sent().Code;

        if (first != second)
            Assert.Equal(AuthResultStatus.InvalidEmailCode, (await Auth().RegisterPatientAsync(Patient(first))).Status);
        Assert.Equal(AuthResultStatus.Success, (await Auth().RegisterPatientAsync(Patient(second))).Status);
    }

    [Fact]
    public async Task With_the_check_switched_off_registering_works_without_a_code_and_the_email_stays_unverified()
    {
        var result = await Auth(required: false).RegisterPatientAsync(Patient(null));

        Assert.Equal(AuthResultStatus.Success, result.Status);
        Assert.Null(_db.Users.Single().EmailVerifiedAt);
    }
}
