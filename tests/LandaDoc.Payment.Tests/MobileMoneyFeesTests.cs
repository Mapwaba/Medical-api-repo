using LandaDoc.Payment.Data;
using LandaDoc.Payment.Models;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LandaDoc.Payment.Tests;

// Mobile money fees on top of the doctor's price: 1% LandaDoc, then Makuta's 3% (same figures as
// mobile_money_fees_test.dart)
public class MobileMoneyFeesTests
{
    [Fact]
    public void Fees_come_on_top_of_the_price()
    {
        var (landaDoc, makuta, total) = MobileMoneyFees.Estimate(25m);

        Assert.Equal(0.25m, landaDoc);
        Assert.Equal(0.76m, makuta);   // 3% of 25.25 = 0.7575
        Assert.Equal(26.01m, total);
        Assert.Equal(25.25m, MobileMoneyFees.AmountToCollect(25m));
    }

    [Theory]
    [InlineData(100, 1.00, 3.03, 104.03)]
    [InlineData(10.50, 0.11, 0.32, 10.93)]   // 0.105 rounds up
    public void Cents_round_half_away_from_zero(decimal price, decimal landaDoc, decimal makuta, decimal total) =>
        Assert.Equal((landaDoc, makuta, total), MobileMoneyFees.Estimate(price));

    [Fact]
    public async Task A_paid_prompt_gives_the_doctor_the_whole_price_and_LandaDoc_its_1_percent()
    {
        var db = new PaymentDbContext(new DbContextOptionsBuilder<PaymentDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var bus = Substitute.For<IPublishEndpoint>();
        // Booked at $25 with the usual 8% commission taken from the doctor ($2)
        var payment = new Models.Payment { AppointmentId = Guid.NewGuid(), DoctorId = Guid.NewGuid(), GrossAmount = 25m, PlatformFee = 2m, NetAmount = 23m };
        var attempt = new MobileMoneyAttempt
        {
            PaymentId = payment.Id, Reference = $"{payment.Id:N}_{Guid.NewGuid():N}", Amount = 25m, LandaDocFee = 0.25m,
            Operator = MobileMoneyOperator.Mpesa, Fee = 0.76m, AmountDebited = 26.01m, AmountCredited = 25.25m,
        };
        db.Payments.Add(payment);
        db.MobileMoneyAttempts.Add(attempt);
        db.SaveChanges();
        var refunds = new CancellationRefunds(db, Substitute.For<IMakutaClient>(), Substitute.For<IStripeRefunds>(), bus,
            new ConfigurationBuilder().Build(), NullLogger<CancellationRefunds>.Instance);

        await new MobileMoneySettlement(db, bus, refunds, NullLogger<MobileMoneySettlement>.Instance)
            .ApplyAsync(attempt.Reference, "mk-1", "TS", null, "test");

        var row = await db.Payments.SingleAsync(p => p.ProviderRef == "mk-1");
        Assert.Equal(25m, row.NetAmount);       // the doctor: the whole price
        Assert.Equal(0.25m, row.PlatformFee);   // LandaDoc: its 1% (no commission from the doctor)
        Assert.Equal(25.25m, row.GrossAmount);  // what LandaDoc received; Makuta kept its own fee
        Assert.Equal(25m, (await new DoctorBalances(db).ForDoctorAsync(payment.DoctorId)).Earned);
    }

    [Fact]
    public async Task A_card_paid_through_Makuta_counts_as_card_and_is_refunded_to_the_card()
    {
        var db = new PaymentDbContext(new DbContextOptionsBuilder<PaymentDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var bus = Substitute.For<IPublishEndpoint>();
        var makuta = Substitute.For<IMakutaClient>();
        var payment = new Models.Payment { AppointmentId = Guid.NewGuid(), DoctorId = Guid.NewGuid(), GrossAmount = 25m, PlatformFee = 2m, NetAmount = 23m };
        var attempt = new MobileMoneyAttempt
        {
            PaymentId = payment.Id, Reference = $"{payment.Id:N}_{Guid.NewGuid():N}", Amount = 25m, LandaDocFee = 0.25m,
            Operator = null, PhoneNumber = "+243810000001", PayerName = "Ruth Ilunga", PayerEmail = "ruth@example.com",
        };
        makuta.RefundToCardAsync(default!, default, default!, default!, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-refund", null));
        db.Payments.Add(payment);
        db.MobileMoneyAttempts.Add(attempt);
        db.SaveChanges();
        var refunds = new CancellationRefunds(db, makuta, Substitute.For<IStripeRefunds>(), bus,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Makuta:ClientId"] = "client" }).Build(),
            NullLogger<CancellationRefunds>.Instance);
        await new MobileMoneySettlement(db, bus, refunds, NullLogger<MobileMoneySettlement>.Instance)
            .ApplyAsync(attempt.Reference, "mk-card", "TS", null, "test");

        var row = await db.Payments.SingleAsync(p => p.ProviderRef == "mk-card");
        Assert.Equal(PaymentProvider.MakutaCard, row.Provider);
        Assert.Equal((25.25m, 0.25m, 25m), (row.GrossAmount, row.PlatformFee, row.NetAmount));

        // The doctor cancels: the whole amount goes back to the card through Makuta
        await refunds.HandleCancellationAsync(new Shared.Events.AppointmentCancelledEvent(
            payment.AppointmentId, payment.DoctorId, payment.PatientId, CancelledBy.Doctor, 100, true, DateTime.UtcNow.AddDays(2), null, DateTime.UtcNow));

        var refund = await db.Refunds.SingleAsync();
        Assert.Equal(PaymentProvider.MakutaCard, refund.Provider);
        Assert.Equal(RefundStatus.Processing, refund.Status);
        Assert.Equal("mk-refund", refund.ProviderRef);
        await makuta.Received(1).RefundToCardAsync(refund.Reference!, 25m, "+243810000001", "ruth@example.com",
            Arg.Any<string>(), Arg.Any<CancellationToken>());
        await makuta.DidNotReceiveWithAnyArgs().PayOutAsync(default!, default, default!, default, default!, default);

        // Makuta confirms the card refund
        await refunds.ApplyPayOutOutcomeAsync(refund.Reference!, "mk-refund", "TS", null, "test");
        Assert.Equal(RefundStatus.Completed, (await db.Refunds.SingleAsync()).Status);
    }

    [Fact]
    public async Task A_refund_gives_back_a_share_of_the_doctors_fee_only()
    {
        var db = new PaymentDbContext(new DbContextOptionsBuilder<PaymentDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var bus = Substitute.For<IPublishEndpoint>();
        var makuta = Substitute.For<IMakutaClient>();
        makuta.PayOutAsync(default!, default, default!, default, default!, default).ReturnsForAnyArgs(new MakutaStartResult(true, "mk-r", null));
        var pending = new Models.Payment { AppointmentId = Guid.NewGuid(), DoctorId = Guid.NewGuid(), GrossAmount = 25m, PlatformFee = 2m, NetAmount = 23m };
        var paid = new Models.Payment
        {
            AppointmentId = pending.AppointmentId, DoctorId = pending.DoctorId, GrossAmount = 25.25m, PlatformFee = 0.25m, NetAmount = 25m,
            Status = PaymentStatus.Completed, Provider = PaymentProvider.Makuta, ProviderRef = "mk-paid", CreatedAt = DateTime.UtcNow.AddMinutes(1),
        };
        db.Payments.AddRange(pending, paid);
        db.MobileMoneyAttempts.Add(new MobileMoneyAttempt
        {
            PaymentId = pending.Id, Reference = $"{pending.Id:N}_x", ProviderTransactionId = "mk-paid", Amount = 25m, LandaDocFee = 0.25m,
            Operator = MobileMoneyOperator.Mpesa, PhoneNumber = "+243810000001",
        });
        db.SaveChanges();
        var refunds = new CancellationRefunds(db, makuta, Substitute.For<IStripeRefunds>(), bus,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Makuta:ClientId"] = "client" }).Build(),
            NullLogger<CancellationRefunds>.Instance);

        // The patient cancels between 48 and 24 hours before: half back
        await refunds.HandleCancellationAsync(new Shared.Events.AppointmentCancelledEvent(
            pending.AppointmentId, pending.DoctorId, pending.PatientId, CancelledBy.Patient, 50, true, DateTime.UtcNow.AddDays(1.5), null, DateTime.UtcNow));

        var refund = await db.Refunds.SingleAsync();
        Assert.Equal(12.50m, refund.Amount);        // half of the $25 consultation, not of $25.25
        Assert.Equal(25m, refund.PaidAmount);       // what the percentage applies to
        var row = await db.Payments.SingleAsync(p => p.Status == PaymentStatus.Refunded);
        Assert.Equal((12.50m, 0m, 12.50m), (row.GrossAmount, row.PlatformFee, row.NetAmount));   // LandaDoc keeps its whole 1%
        Assert.Equal(12.50m, (await new DoctorBalances(db).ForDoctorAsync(pending.DoctorId)).Earned);   // the doctor keeps the other half
        await makuta.Received(1).PayOutAsync(refund.Reference!, 12.50m, "+243810000001", MobileMoneyOperator.Mpesa, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_card_refund_Makuta_refuses_goes_to_the_admins()
    {
        var db = new PaymentDbContext(new DbContextOptionsBuilder<PaymentDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var bus = Substitute.For<IPublishEndpoint>();
        var makuta = Substitute.For<IMakutaClient>();
        makuta.RefundToCardAsync(default!, default, default!, default!, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(false, null, "Card refunds not enabled"));
        var pending = new Models.Payment { AppointmentId = Guid.NewGuid(), DoctorId = Guid.NewGuid(), GrossAmount = 25m, PlatformFee = 2m, NetAmount = 23m };
        var paid = new Models.Payment
        {
            AppointmentId = pending.AppointmentId, DoctorId = pending.DoctorId, GrossAmount = 25.25m, PlatformFee = 0.25m, NetAmount = 25m,
            Status = PaymentStatus.Completed, Provider = PaymentProvider.MakutaCard, ProviderRef = "mk-card", CreatedAt = DateTime.UtcNow.AddMinutes(1),
        };
        db.Payments.AddRange(pending, paid);
        db.MobileMoneyAttempts.Add(new MobileMoneyAttempt
        {
            PaymentId = pending.Id, Reference = $"{pending.Id:N}_x", ProviderTransactionId = "mk-card", Amount = 25m,
            PhoneNumber = "+243810000001", PayerEmail = "ruth@example.com",
        });
        db.SaveChanges();
        var refunds = new CancellationRefunds(db, makuta, Substitute.For<IStripeRefunds>(), bus,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Makuta:ClientId"] = "client" }).Build(),
            NullLogger<CancellationRefunds>.Instance);

        await refunds.HandleCancellationAsync(new Shared.Events.AppointmentCancelledEvent(
            pending.AppointmentId, pending.DoctorId, pending.PatientId, CancelledBy.Doctor, 100, true, DateTime.UtcNow.AddDays(2), null, DateTime.UtcNow));

        var refund = await db.Refunds.SingleAsync();
        Assert.Equal(RefundStatus.ToSendByHand, refund.Status);
        Assert.Equal("Makuta: Card refunds not enabled", refund.Note);
    }

    [Fact]
    public async Task A_prompt_sent_before_fees_on_top_keeps_the_booking_commission()
    {
        var db = new PaymentDbContext(new DbContextOptionsBuilder<PaymentDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var bus = Substitute.For<IPublishEndpoint>();
        var payment = new Models.Payment { AppointmentId = Guid.NewGuid(), GrossAmount = 25m, PlatformFee = 2m, NetAmount = 23m };
        var attempt = new MobileMoneyAttempt { PaymentId = payment.Id, Reference = $"{payment.Id:N}_{Guid.NewGuid():N}", Amount = 25m, Operator = MobileMoneyOperator.Airtel };
        db.Payments.Add(payment);
        db.MobileMoneyAttempts.Add(attempt);
        db.SaveChanges();
        var refunds = new CancellationRefunds(db, Substitute.For<IMakutaClient>(), Substitute.For<IStripeRefunds>(), bus,
            new ConfigurationBuilder().Build(), NullLogger<CancellationRefunds>.Instance);

        await new MobileMoneySettlement(db, bus, refunds, NullLogger<MobileMoneySettlement>.Instance)
            .ApplyAsync(attempt.Reference, "mk-1", "TS", null, "test");

        var row = await db.Payments.SingleAsync(p => p.ProviderRef == "mk-1");
        Assert.Equal((25m, 2m, 23m), (row.GrossAmount, row.PlatformFee, row.NetAmount));
    }
}
