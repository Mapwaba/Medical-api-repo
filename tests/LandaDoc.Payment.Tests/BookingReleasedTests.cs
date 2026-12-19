using System.Security.Claims;
using LandaDoc.Payment.Consumers;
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

// An unpaid booking released when its time to pay ran out (Appointment's expiry sweep)
public class BookingReleasedTests
{
    private readonly PaymentDbContext _db = new(new DbContextOptionsBuilder<PaymentDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPublishEndpoint _bus = Substitute.For<IPublishEndpoint>();
    private readonly IMakutaClient _makuta = Substitute.For<IMakutaClient>();
    private readonly Guid _patient = Guid.NewGuid();

    public BookingReleasedTests()
    {
        _makuta.PayOutAsync(default!, default, default!, default, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-refund", null));
        _makuta.CollectAsync(default!, default, default!, default, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-1", null));
    }

    private CancellationRefunds Refunds => new(_db, _makuta, Substitute.For<IStripeRefunds>(), _bus,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Makuta:ClientId"] = "client" }).Build(),
        NullLogger<CancellationRefunds>.Instance);

    private Models.Payment Booking()
    {
        var payment = new Models.Payment { AppointmentId = Guid.NewGuid(), DoctorId = Guid.NewGuid(), PatientId = _patient, GrossAmount = 25m, PlatformFee = 2m, NetAmount = 23m };
        _db.Payments.Add(payment);
        _db.SaveChanges();
        return payment;
    }

    private Task ReleaseAsync(Models.Payment payment)
    {
        var ctx = Substitute.For<ConsumeContext<BookingExpiredEvent>>();
        ctx.Message.Returns(new BookingExpiredEvent(payment.AppointmentId, payment.DoctorId, payment.PatientId, DateTime.UtcNow));
        return new BookingExpiredConsumer(_db, NullLogger<BookingExpiredConsumer>.Instance).Consume(ctx);
    }

    [Fact]
    public async Task A_released_booking_is_closed_with_the_cancellation_marker()
    {
        var payment = Booking();

        await ReleaseAsync(payment);

        var latest = await _db.Payments.OrderByDescending(p => p.CreatedAt).FirstAsync();
        Assert.Equal(PaymentStatus.Failed, latest.Status);
        Assert.Equal(CancellationRefunds.CancelledRef(payment.AppointmentId), latest.ProviderRef);
    }

    [Fact]
    public async Task Paying_a_released_booking_is_refused_with_a_clear_reason()
    {
        var payment = Booking();
        await Task.Delay(5);
        await ReleaseAsync(payment);
        var controller = new PaymentsController(_db, new ConfigurationBuilder().Build(), _bus, _makuta, Refunds, NullLogger<PaymentsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _patient.ToString()), new Claim(ClaimTypes.Country, "CD")], "test")),
                },
            },
        };

        var result = await controller.Initiate(payment.Id,
            new InitiatePaymentRequest(PaymentProvider.Makuta, "0810000001", MobileMoneyOperator.Mpesa, "Ruth Ilunga"));

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("booking_closed", System.Text.Json.JsonSerializer.Serialize(conflict.Value));
        await _makuta.DidNotReceiveWithAnyArgs().CollectAsync(default!, default, default!, default, default!, default);
    }

    private PaymentsController Controller() => new(_db, new ConfigurationBuilder().Build(), _bus, _makuta, Refunds, NullLogger<PaymentsController>.Instance)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _patient.ToString()), new Claim(ClaimTypes.Country, "CD")], "test")),
            },
        },
    };

    // A failed mobile money attempt recorded on the booking's ledger
    private async Task<Models.Payment> FailedAttemptAsync(Models.Payment booking)
    {
        var attempt = new MobileMoneyAttempt { PaymentId = booking.Id, Reference = $"{booking.Id:N}_{Guid.NewGuid():N}", Amount = 25m, Operator = MobileMoneyOperator.Mpesa };
        _db.MobileMoneyAttempts.Add(attempt);
        _db.SaveChanges();
        await Task.Delay(5);
        await new MobileMoneySettlement(_db, _bus, Refunds, NullLogger<MobileMoneySettlement>.Instance)
            .ApplyAsync(attempt.Reference, $"mk-fail-{Guid.NewGuid():N}", "TF", "Solde insuffisant", "callback");
        return await _db.Payments.OrderByDescending(p => p.CreatedAt).FirstAsync(p => p.AppointmentId == booking.AppointmentId);
    }

    [Fact]
    public async Task After_a_failed_attempt_the_patient_can_pay_again_from_the_failed_row()
    {
        var booking = Booking();
        var failed = await FailedAttemptAsync(booking);
        Assert.Equal(PaymentStatus.Failed, failed.Status);
        Assert.Equal(25m, failed.GrossAmount);   // nothing collected: the doctor's price is still what's shown

        // The apps send the latest row's id: the Failed one
        var result = await Controller().Initiate(failed.Id,
            new InitiatePaymentRequest(PaymentProvider.Makuta, "0970000001", MobileMoneyOperator.Airtel, "Ruth Ilunga"));

        Assert.IsType<OkObjectResult>(result);
        var second = await _db.MobileMoneyAttempts.OrderByDescending(a => a.CreatedAt).FirstAsync();
        Assert.Equal(booking.Id, second.PaymentId);   // still against the booking's Pending row
        Assert.Equal(MobileMoneyOperator.Airtel, second.Operator);
    }

    [Fact]
    public async Task A_booking_released_after_a_failed_attempt_is_closed_too()
    {
        var booking = Booking();
        await FailedAttemptAsync(booking);
        await Task.Delay(5);

        await ReleaseAsync(booking);

        var latest = await _db.Payments.OrderByDescending(p => p.CreatedAt).FirstAsync();
        Assert.Equal(CancellationRefunds.CancelledRef(booking.AppointmentId), latest.ProviderRef);
        Assert.IsType<ConflictObjectResult>(await Controller().Initiate(booking.Id,
            new InitiatePaymentRequest(PaymentProvider.Makuta, "0810000001", MobileMoneyOperator.Mpesa, "Ruth Ilunga")));
    }

    [Fact]
    public async Task Cancelling_after_a_failed_attempt_closes_the_booking()
    {
        var booking = Booking();
        await FailedAttemptAsync(booking);
        await Task.Delay(5);

        await Refunds.HandleCancellationAsync(new AppointmentCancelledEvent(
            booking.AppointmentId, booking.DoctorId, _patient, CancelledBy.Patient, 100, false, DateTime.UtcNow.AddDays(2), null, DateTime.UtcNow));

        var latest = await _db.Payments.OrderByDescending(p => p.CreatedAt).FirstAsync();
        Assert.Equal(CancellationRefunds.CancelledRef(booking.AppointmentId), latest.ProviderRef);
        Assert.Empty(_db.Refunds);   // nothing was paid
    }

    [Fact]
    public async Task A_payment_approved_after_the_release_is_refunded_in_full()
    {
        var payment = Booking();
        var attempt = new MobileMoneyAttempt
        {
            PaymentId = payment.Id, Reference = $"{payment.Id:N}_{Guid.NewGuid():N}", Amount = 25m, LandaDocFee = 0.25m,
            Operator = MobileMoneyOperator.Mpesa, PhoneNumber = "+243810000001", PayerName = "Ruth Ilunga",
        };
        _db.MobileMoneyAttempts.Add(attempt);
        _db.SaveChanges();
        await Task.Delay(5);
        await ReleaseAsync(payment);   // time ran out while the patient was confirming

        await new MobileMoneySettlement(_db, _bus, Refunds, NullLogger<MobileMoneySettlement>.Instance)
            .ApplyAsync(attempt.Reference, "mk-1", "TS", null, "callback");

        var refund = await _db.Refunds.SingleAsync();
        Assert.Equal(25m, refund.Amount);   // the consultation fee; LandaDoc keeps its 1%
        await _makuta.Received(1).PayOutAsync(refund.Reference!, 25m, "+243810000001", MobileMoneyOperator.Mpesa, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _bus.DidNotReceive().Publish(Arg.Any<PaymentCompletedEvent>(), Arg.Any<CancellationToken>());
    }
}
