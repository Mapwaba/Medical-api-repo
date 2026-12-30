using LandaDoc.Payment.Data;
using LandaDoc.Payment.Models;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.DTOs;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LandaDoc.Payment.Tests;

// Cash at the clinic (decided 2026-12-23): a 40% deposit paid online confirms the booking, the
// rest is paid to the doctor in cash; the deposit follows the cancellation rule like a full payment
public class CashAtClinicTests
{
    [Fact]
    public void The_deposit_is_40_percent_and_LandaDoc_takes_1_percent_of_the_whole_price()
    {
        var (deposit, landaDoc, makuta, total, cash) = MobileMoneyFees.EstimateDeposit(30m);

        Assert.Equal(12m, deposit);
        Assert.Equal(0.30m, landaDoc);   // 1% of $30, not of the deposit
        Assert.Equal(0.37m, makuta);     // 3% of 12.30 = 0.369
        Assert.Equal(12.67m, total);
        Assert.Equal(18m, cash);
    }

    [Fact]
    public async Task Choosing_cash_asks_Makuta_for_the_deposit_only_and_remembers_the_cash_due()
    {
        var (db, bus, makuta) = Setup();
        makuta.CollectAsync(default!, default, default!, default, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-1", null));
        var booking = Booking(db, 30m);

        var result = await new MakutaCheckout(db, new ConfigurationBuilder().Build(), bus, makuta, NullLogger.Instance)
            .MobileMoneyAsync(booking, "0810000001", MobileMoneyOperator.Mpesa, "Ruth Ilunga", cashAtClinic: true);

        await makuta.Received(1).CollectAsync(Arg.Any<string>(), 12.30m, "+243810000001", MobileMoneyOperator.Mpesa,
            Arg.Any<string>(), Arg.Any<CancellationToken>());
        var attempt = await db.MobileMoneyAttempts.SingleAsync();
        Assert.Equal((12m, 18m, 0.30m), (attempt.Amount, attempt.CashDue, attempt.LandaDocFee));
        var answer = Assert.IsType<InitiatePaymentResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal((12m, 0.37m, 12.67m, 18m), (answer.Price, answer.Fee, answer.Total, answer.CashDue));
    }

    [Fact]
    public async Task Paying_in_full_is_unchanged()
    {
        var (db, bus, makuta) = Setup();
        makuta.CollectAsync(default!, default, default!, default, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-1", null));
        var booking = Booking(db, 30m);

        await new MakutaCheckout(db, new ConfigurationBuilder().Build(), bus, makuta, NullLogger.Instance)
            .MobileMoneyAsync(booking, "0810000001", MobileMoneyOperator.Mpesa, "Ruth Ilunga");

        await makuta.Received(1).CollectAsync(Arg.Any<string>(), 30.30m, Arg.Any<string>(), Arg.Any<MobileMoneyOperator>(),
            Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Null((await db.MobileMoneyAttempts.SingleAsync()).CashDue);
    }

    [Fact]
    public async Task A_paid_deposit_confirms_the_booking_with_the_cash_still_due()
    {
        var (db, bus, _) = Setup();
        var booking = Booking(db, 30m);
        var attempt = Attempt(db, booking);

        await Settlement(db, bus).ApplyAsync(attempt.Reference, "mk-dep", "TS", null, "test");

        var row = await db.Payments.SingleAsync(p => p.ProviderRef == "mk-dep");
        Assert.Equal((12.30m, 0.30m, 12m, 18m), (row.GrossAmount, row.PlatformFee, row.NetAmount, row.CashDue));
        // Only the deposit is LandaDoc's to pay out: the cash goes straight to the doctor
        Assert.Equal(12m, (await new DoctorBalances(db).ForDoctorAsync(booking.DoctorId)).Earned);
        await bus.Received(1).Publish(Arg.Any<PaymentCompletedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_deposit_leaves_no_cash_due()
    {
        var (db, bus, _) = Setup();
        var booking = Booking(db, 30m);
        var attempt = Attempt(db, booking);

        await Settlement(db, bus).ApplyAsync(attempt.Reference, "mk-dep", "TF", "Insufficient balance", "test");

        Assert.Null((await db.Payments.SingleAsync(p => p.ProviderRef == "mk-dep")).CashDue);
    }

    [Fact]
    public async Task A_late_cancellation_leaves_the_deposit_with_the_doctor()
    {
        var (db, bus, makuta) = Setup();
        var booking = Booking(db, 30m);
        var attempt = Attempt(db, booking);
        var refunds = Refunds(db, bus, makuta);
        await new MobileMoneySettlement(db, bus, refunds, NullLogger<MobileMoneySettlement>.Instance)
            .ApplyAsync(attempt.Reference, "mk-dep", "TS", null, "test");

        // The patient cancels the same day: 0% back
        await refunds.HandleCancellationAsync(new AppointmentCancelledEvent(
            booking.AppointmentId, booking.DoctorId, booking.PatientId, CancelledBy.Patient, 0, true, DateTime.UtcNow.AddHours(3), null, DateTime.UtcNow));

        Assert.Empty(db.Refunds);
        Assert.Equal(12m, (await new DoctorBalances(db).ForDoctorAsync(booking.DoctorId)).Earned);
        await makuta.DidNotReceiveWithAnyArgs().PayOutAsync(default!, default, default!, default, default!, default);
    }

    [Fact]
    public async Task An_early_cancellation_gives_the_deposit_back()
    {
        var (db, bus, makuta) = Setup();
        makuta.PayOutAsync(default!, default, default!, default, default!, default).ReturnsForAnyArgs(new MakutaStartResult(true, "mk-r", null));
        var booking = Booking(db, 30m);
        var attempt = Attempt(db, booking);
        var refunds = Refunds(db, bus, makuta);
        await new MobileMoneySettlement(db, bus, refunds, NullLogger<MobileMoneySettlement>.Instance)
            .ApplyAsync(attempt.Reference, "mk-dep", "TS", null, "test");

        // More than 48 h before: all of the deposit back (LandaDoc's and Makuta's fees aren't refunded)
        await refunds.HandleCancellationAsync(new AppointmentCancelledEvent(
            booking.AppointmentId, booking.DoctorId, booking.PatientId, CancelledBy.Patient, 100, true, DateTime.UtcNow.AddDays(3), null, DateTime.UtcNow));

        var refund = await db.Refunds.SingleAsync();
        Assert.Equal((12m, 12m), (refund.Amount, refund.PaidAmount));
        Assert.Equal(0m, (await new DoctorBalances(db).ForDoctorAsync(booking.DoctorId)).Earned);
        await makuta.Received(1).PayOutAsync(refund.Reference!, 12m, "+243810000001", MobileMoneyOperator.Mpesa, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_paid_deposit_gets_a_6_digit_code_for_the_patient()
    {
        var (db, bus, _) = Setup();
        var booking = Booking(db, 30m);
        var attempt = Attempt(db, booking);

        await Settlement(db, bus).ApplyAsync(attempt.Reference, "mk-dep", "TS", null, "test");

        var code = (await db.Payments.SingleAsync(p => p.ProviderRef == "mk-dep")).CashCode;
        Assert.Matches("^[0-9]{6}$", code!);
        // ...and it's sent to the patient with the confirmation (in-app, email, SMS)
        await bus.Received(1).Publish(Arg.Is<PaymentCompletedEvent>(e => e.CashDue == 18m && e.CashCode == code), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Every_doctor_takes_cash_until_they_switch_it_off()
    {
        var (db, _, _) = Setup();
        var doctor = Guid.NewGuid();
        var controller = Cash(db, doctor, "Doctor");

        Assert.True(await CashAtClinic.AcceptedByAsync(db, doctor));
        await controller.SaveMine(new SaveCashOptionRequest(false), default);
        Assert.False(await CashAtClinic.AcceptedByAsync(db, doctor));
        await controller.SaveMine(new SaveCashOptionRequest(true), default);
        Assert.True(await CashAtClinic.AcceptedByAsync(db, doctor));
        Assert.Empty(db.DoctorCashChoices);   // back to the default
    }

    [Fact]
    public async Task The_doctor_records_the_cash_with_the_patients_code_once()
    {
        var (db, bus, _) = Setup();
        var booking = Booking(db, 30m);
        var attempt = Attempt(db, booking);
        await Settlement(db, bus).ApplyAsync(attempt.Reference, "mk-dep", "TS", null, "test");
        var code = (await db.Payments.SingleAsync(p => p.ProviderRef == "mk-dep")).CashCode!;
        var controller = Cash(db, booking.DoctorId, "Doctor");

        var wrong = await controller.Collected(booking.AppointmentId, new RecordCashRequest(code == "000000" ? "111111" : "000000"), default);
        Assert.IsType<BadRequestObjectResult>(wrong);
        Assert.Empty(db.CashCollections);

        // Typed with a space, as people read it out
        var right = await controller.Collected(booking.AppointmentId, new RecordCashRequest($"{code[..3]} {code[3..]}"), default);
        Assert.IsType<OkObjectResult>(right);
        var collection = await db.CashCollections.SingleAsync();
        Assert.Equal(18m, collection.Amount);
        // Not LandaDoc's money: the doctor's balance is still only the deposit
        Assert.Equal(12m, (await new DoctorBalances(db).ForDoctorAsync(booking.DoctorId)).Earned);

        Assert.IsType<ConflictObjectResult>(await controller.Collected(booking.AppointmentId, new RecordCashRequest(code), default));
    }

    [Fact]
    public async Task Another_doctor_cant_record_the_cash()
    {
        var (db, bus, _) = Setup();
        var booking = Booking(db, 30m);
        var attempt = Attempt(db, booking);
        await Settlement(db, bus).ApplyAsync(attempt.Reference, "mk-dep", "TS", null, "test");
        var code = (await db.Payments.SingleAsync(p => p.ProviderRef == "mk-dep")).CashCode!;

        var result = await Cash(db, Guid.NewGuid(), "Doctor").Collected(booking.AppointmentId, new RecordCashRequest(code), default);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Cash_cant_be_recorded_after_the_deposit_was_refunded()
    {
        var (db, bus, makuta) = Setup();
        makuta.PayOutAsync(default!, default, default!, default, default!, default).ReturnsForAnyArgs(new MakutaStartResult(true, "mk-r", null));
        var booking = Booking(db, 30m);
        var attempt = Attempt(db, booking);
        var refunds = Refunds(db, bus, makuta);
        await new MobileMoneySettlement(db, bus, refunds, NullLogger<MobileMoneySettlement>.Instance)
            .ApplyAsync(attempt.Reference, "mk-dep", "TS", null, "test");
        var code = (await db.Payments.SingleAsync(p => p.ProviderRef == "mk-dep")).CashCode!;
        await refunds.HandleCancellationAsync(new AppointmentCancelledEvent(
            booking.AppointmentId, booking.DoctorId, booking.PatientId, CancelledBy.Doctor, 100, true, DateTime.UtcNow.AddDays(1), null, DateTime.UtcNow));

        var result = await Cash(db, booking.DoctorId, "Doctor").Collected(booking.AppointmentId, new RecordCashRequest(code), default);

        Assert.IsType<ConflictObjectResult>(result);
    }

    // The cash endpoints as a signed-in doctor (or assistant); Appointment answers that it's not cancelled
    private static Controllers.CashController Cash(PaymentDbContext db, Guid userId, string role)
    {
        var lookup = Substitute.For<IAppointmentLookup>();
        lookup.GetAsync(default, default!, default).ReturnsForAnyArgs((AppointmentDto?)null);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
        [
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId.ToString()),
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, role),
        ], "test"));
        return new Controllers.CashController(db, lookup, Substitute.For<IPublishEndpoint>(), NullLogger<Controllers.CashController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = user } },
        };
    }

    private static (PaymentDbContext, IPublishEndpoint, IMakutaClient) Setup() => (
        new PaymentDbContext(new DbContextOptionsBuilder<PaymentDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options),
        Substitute.For<IPublishEndpoint>(),
        Substitute.For<IMakutaClient>());

    private static Models.Payment Booking(PaymentDbContext db, decimal price)
    {
        var booking = new Models.Payment { AppointmentId = Guid.NewGuid(), DoctorId = Guid.NewGuid(), PatientId = Guid.NewGuid(), GrossAmount = price, PlatformFee = 0m, NetAmount = price };
        db.Payments.Add(booking);
        db.SaveChanges();
        return booking;
    }

    // The $12 deposit of a $30 booking, prompted on M-Pesa
    private static MobileMoneyAttempt Attempt(PaymentDbContext db, Models.Payment booking)
    {
        var attempt = new MobileMoneyAttempt
        {
            PaymentId = booking.Id, Reference = $"{booking.Id:N}_{Guid.NewGuid():N}", Amount = 12m, CashDue = 18m, LandaDocFee = 0.30m,
            Operator = MobileMoneyOperator.Mpesa, PhoneNumber = "+243810000001",
        };
        db.MobileMoneyAttempts.Add(attempt);
        db.SaveChanges();
        return attempt;
    }

    private static CancellationRefunds Refunds(PaymentDbContext db, IPublishEndpoint bus, IMakutaClient makuta) =>
        new(db, makuta, Substitute.For<IStripeRefunds>(), bus,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Makuta:ClientId"] = "client" }).Build(),
            NullLogger<CancellationRefunds>.Instance);

    private static MobileMoneySettlement Settlement(PaymentDbContext db, IPublishEndpoint bus) =>
        new(db, bus, Refunds(db, bus, Substitute.For<IMakutaClient>()), NullLogger<MobileMoneySettlement>.Instance);
}
