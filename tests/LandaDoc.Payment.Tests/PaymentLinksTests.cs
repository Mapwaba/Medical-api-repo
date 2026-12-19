using System.Security.Claims;
using LandaDoc.Payment.Controllers;
using LandaDoc.Payment.Data;
using LandaDoc.Payment.Models;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LandaDoc.Payment.Tests;

// Someone else pays a booking through a link, without a LandaDoc account
public class PaymentLinksTests
{
    private readonly PaymentDbContext _db = new(new DbContextOptionsBuilder<PaymentDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPublishEndpoint _bus = Substitute.For<IPublishEndpoint>();
    private readonly IMakutaClient _makuta = Substitute.For<IMakutaClient>();
    private readonly IAppointmentLookup _appointments = Substitute.For<IAppointmentLookup>();
    private readonly Guid _patient = Guid.NewGuid();
    private readonly Guid _clinic = Guid.NewGuid();
    // Slot times are the doctor's clock (Kinshasa, UTC+1), stored as UTC
    private DateTime _slot = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(10).AddHours(10), DateTimeKind.Utc);

    public PaymentLinksTests()
    {
        _makuta.CollectAsync(default!, default, default!, default, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-1", null));
        _makuta.CollectByCardAsync(default!, default, default!, default!, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-card", null, RedirectUrl: "https://pay.makuta.test/card"));
    }

    private Models.Payment Booking()
    {
        var payment = new Models.Payment { AppointmentId = Guid.NewGuid(), DoctorId = Guid.NewGuid(), PatientId = _patient, GrossAmount = 25m, PlatformFee = 2m, NetAmount = 23m };
        _db.Payments.Add(payment);
        _db.SaveChanges();
        _appointments.GetAsync(payment.AppointmentId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new AppointmentDto(payment.AppointmentId, 1042, payment.DoctorId, _patient, _clinic, _slot, _slot.AddMinutes(30),
                null, AppointmentStatus.Pending, null, null, null, null, null, DateTime.UtcNow));
        return payment;
    }

    private PaymentLinksController Controller(Guid? user = null) => new(_db,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:PatientBaseUrl"] = "https://www.landadoc.fr/" }).Build(),
        _bus, _makuta, _appointments, NullLogger<PaymentLinksController>.Instance)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = user is null
                    ? new ClaimsPrincipal(new ClaimsIdentity())
                    : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Value.ToString())], "test")),
            },
        },
    };

    private async Task<PaymentLinkDto> CreateAsync(Models.Payment payment)
    {
        var result = await Controller(_patient).Create(new CreatePaymentLinkRequest(payment.Id, "Ruth Mbuyi Ilunga"), default);
        return Assert.IsType<PaymentLinkDto>(Assert.IsType<OkObjectResult>(result).Value);
    }

    [Fact]
    public async Task Making_a_link_keeps_the_booking_24_hours()
    {
        var payment = Booking();

        var link = await CreateAsync(payment);

        Assert.Equal(43, link.Token.Length);
        Assert.Equal($"https://www.landadoc.fr/pay/{link.Token}", link.Url);
        Assert.InRange(link.ExpiresAt, DateTime.UtcNow.AddHours(24).AddMinutes(-1), DateTime.UtcNow.AddHours(24).AddMinutes(1));
        await _bus.Received(1).Publish(Arg.Is<PaymentStartedEvent>(e => e.AppointmentId == payment.AppointmentId && e.HoldUntil == link.ExpiresAt), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_link_never_works_past_the_appointment()
    {
        // In 5 hours on the Kinshasa clock (UTC+1): the link stops when it starts, 5 hours from now
        _slot = DateTime.SpecifyKind(DateTime.UtcNow.AddHours(6), DateTimeKind.Utc);
        var payment = Booking();

        var link = await CreateAsync(payment);

        Assert.InRange(link.ExpiresAt, DateTime.UtcNow.AddHours(5).AddMinutes(-1), DateTime.UtcNow.AddHours(5).AddMinutes(1));
    }

    [Fact]
    public async Task Asking_again_gives_the_same_link_without_holding_longer()
    {
        var payment = Booking();
        var first = await CreateAsync(payment);
        _bus.ClearReceivedCalls();

        var second = await CreateAsync(payment);

        Assert.Equal(first.Token, second.Token);
        await _bus.DidNotReceiveWithAnyArgs().Publish(Arg.Any<PaymentStartedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Only_the_patient_or_whoever_booked_can_make_one()
    {
        var payment = Booking();

        var result = await Controller(Guid.NewGuid()).Create(new CreatePaymentLinkRequest(payment.Id), default);

        Assert.IsType<ForbidResult>(result);
        Assert.Empty(_db.PaymentLinks);
    }

    [Fact]
    public async Task The_public_page_shows_the_booking_with_a_short_name()
    {
        var payment = Booking();
        var link = await CreateAsync(payment);

        var result = await Controller().GetPublic(link.Token, default);

        var dto = Assert.IsType<PublicPaymentLinkDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(PaymentLinkState.Payable, dto.State);
        Assert.Equal("Ruth M.", dto.PatientName);
        Assert.Equal(payment.DoctorId, dto.DoctorId);
        Assert.Equal(_clinic, dto.ClinicId);
        Assert.Equal(_slot, dto.SlotStart);
        Assert.Equal(25m, dto.Price);
    }

    [Fact]
    public async Task An_unknown_token_is_not_found()
    {
        Booking();
        Assert.IsType<NotFoundResult>(await Controller().GetPublic("not-a-real-token", default));
    }

    [Fact]
    public async Task Someone_without_an_account_pays_by_mobile_money()
    {
        var payment = Booking();
        var link = await CreateAsync(payment);

        var result = await Controller().Pay(link.Token,
            new PayByLinkRequest(PaymentProvider.Makuta, "Jean Kabila", "0810000001", MobileMoneyOperator.Mpesa), default);

        Assert.IsType<OkObjectResult>(result);
        var attempt = await _db.MobileMoneyAttempts.SingleAsync();
        Assert.Equal(payment.Id, attempt.PaymentId);
        Assert.Equal("Jean Kabila", attempt.PayerName);   // a refund goes back to whoever paid
        Assert.Equal("+243810000001", attempt.PhoneNumber);
    }

    [Fact]
    public async Task Paying_by_card_from_abroad_needs_an_email_and_accepts_a_foreign_number()
    {
        var payment = Booking();
        var link = await CreateAsync(payment);

        var noEmail = await Controller().Pay(link.Token, new PayByLinkRequest(PaymentProvider.MakutaCard, "Jean Kabila", "+33612345678"), default);
        Assert.IsType<BadRequestObjectResult>(noEmail);

        var result = await Controller().Pay(link.Token,
            new PayByLinkRequest(PaymentProvider.MakutaCard, "Jean Kabila", "+33612345678", Email: "jean@example.com"), default);

        var response = Assert.IsType<InitiatePaymentResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("https://pay.makuta.test/card", response.CheckoutUrl);
        var attempt = await _db.MobileMoneyAttempts.SingleAsync();
        Assert.Null(attempt.Operator);
        Assert.Equal("+33612345678", attempt.PhoneNumber);
        Assert.Equal("jean@example.com", attempt.PayerEmail);
    }

    [Fact]
    public async Task An_expired_link_can_no_longer_pay()
    {
        var payment = Booking();
        var link = await CreateAsync(payment);
        var row = await _db.PaymentLinks.SingleAsync();
        row.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        var result = await Controller().Pay(link.Token,
            new PayByLinkRequest(PaymentProvider.Makuta, "Jean Kabila", "0810000001", MobileMoneyOperator.Mpesa), default);

        Assert.IsType<ConflictObjectResult>(result);
        await _makuta.DidNotReceiveWithAnyArgs().CollectAsync(default!, default, default!, default, default!, default);
        // and the patient can't make another one to hold the booking longer
        Assert.IsType<ConflictObjectResult>(await Controller(_patient).Create(new CreatePaymentLinkRequest(payment.Id), default));
    }

    [Fact]
    public async Task A_paid_booking_shows_as_paid_and_takes_no_more_payments()
    {
        var payment = Booking();
        var link = await CreateAsync(payment);
        await Task.Delay(5);
        _db.Payments.Add(new Models.Payment
        {
            AppointmentId = payment.AppointmentId, DoctorId = payment.DoctorId, PatientId = _patient,
            GrossAmount = 25.25m, PlatformFee = 0.25m, NetAmount = 25m, Status = PaymentStatus.Completed,
            Provider = PaymentProvider.Makuta, ProviderRef = "mk-paid",
        });
        await _db.SaveChangesAsync();

        var page = Assert.IsType<PublicPaymentLinkDto>(Assert.IsType<OkObjectResult>(await Controller().GetPublic(link.Token, default)).Value);
        Assert.Equal(PaymentLinkState.Paid, page.State);
        Assert.IsType<ConflictObjectResult>(await Controller().Pay(link.Token,
            new PayByLinkRequest(PaymentProvider.Makuta, "Jean Kabila", "0810000001", MobileMoneyOperator.Mpesa), default));
    }

    [Fact]
    public async Task Attempts_through_a_link_are_capped()
    {
        var payment = Booking();
        var link = await CreateAsync(payment);
        var row = await _db.PaymentLinks.SingleAsync();
        row.Attempts = PaymentLinksController.MaxAttempts;
        await _db.SaveChangesAsync();

        var result = await Controller().Pay(link.Token,
            new PayByLinkRequest(PaymentProvider.Makuta, "Jean Kabila", "0810000001", MobileMoneyOperator.Mpesa), default);

        Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task A_mistyped_number_does_not_use_up_an_attempt()
    {
        var payment = Booking();
        var link = await CreateAsync(payment);

        var result = await Controller().Pay(link.Token,
            new PayByLinkRequest(PaymentProvider.Makuta, "Jean Kabila", "+33612345678", MobileMoneyOperator.Mpesa), default);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, (await _db.PaymentLinks.SingleAsync()).Attempts);
    }

    // Cancellation refunds go back to whoever paid through the link (decided 2026-11-27), not to
    // the patient: the relative's card, or the relative's mobile money number
    private CancellationRefunds Refunds => new(_db, _makuta, Substitute.For<IStripeRefunds>(), _bus,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Makuta:ClientId"] = "client" }).Build(),
        NullLogger<CancellationRefunds>.Instance);

    private async Task PaidThroughLinkThenCancelledAsync(Models.Payment payment, PayByLinkRequest request, string makutaId)
    {
        var link = await CreateAsync(payment);
        Assert.IsType<OkObjectResult>(await Controller().Pay(link.Token, request, default));
        var attempt = await _db.MobileMoneyAttempts.SingleAsync();
        attempt.ProviderTransactionId = makutaId;
        await _db.SaveChangesAsync();
        await Task.Delay(5);
        await new MobileMoneySettlement(_db, _bus, Refunds, NullLogger<MobileMoneySettlement>.Instance)
            .ApplyAsync(attempt.Reference, makutaId, "TS", null, "callback");
        await Refunds.HandleCancellationAsync(new AppointmentCancelledEvent(payment.AppointmentId, payment.DoctorId, _patient,
            CancelledBy.Doctor, 100, true, _slot, null, DateTime.UtcNow));
    }

    [Fact]
    public async Task A_cancelled_booking_paid_by_a_relatives_card_is_refunded_to_that_card()
    {
        var payment = Booking();
        _makuta.RefundToCardAsync(default!, default, default!, default!, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-refund", null));

        await PaidThroughLinkThenCancelledAsync(payment,
            new PayByLinkRequest(PaymentProvider.MakutaCard, "Jean Kabila", "+33612345678", Email: "jean@example.com"), "mk-card-paid");

        var refund = await _db.Refunds.SingleAsync();
        Assert.Equal(PaymentProvider.MakutaCard, refund.Provider);
        Assert.Equal("Jean Kabila", refund.PayerName);
        Assert.Equal("+33612345678", refund.PhoneNumber);
        Assert.Equal("jean@example.com", refund.PayerEmail);
        await _makuta.Received(1).RefundToCardAsync(refund.Reference!, 25m, "+33612345678", "jean@example.com",
            Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_cancelled_booking_paid_by_a_relatives_mobile_money_is_refunded_to_that_number()
    {
        var payment = Booking();
        _makuta.PayOutAsync(default!, default, default!, default, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-refund", null));

        await PaidThroughLinkThenCancelledAsync(payment,
            new PayByLinkRequest(PaymentProvider.Makuta, "Jean Kabila", "0970000001", MobileMoneyOperator.Airtel), "mk-mm-paid");

        var refund = await _db.Refunds.SingleAsync();
        Assert.Equal("Jean Kabila", refund.PayerName);
        await _makuta.Received(1).PayOutAsync(refund.Reference!, 25m, "+243970000001", MobileMoneyOperator.Airtel,
            Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Ruth Mbuyi Ilunga", "Ruth M.")]
    [InlineData("  Ruth  ", "Ruth")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Names_are_shortened(string? name, string? expected) =>
        Assert.Equal(expected, PaymentLinksController.ShortName(name));
}
