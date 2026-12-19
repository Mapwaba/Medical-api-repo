using LandaDoc.Payment.Data;
using LandaDoc.Payment.Models;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LandaDoc.Payment.Tests;

// What a cancellation does to the money (CancellationPolicy, CancellationRefunds)
public class CancellationRefundsTests
{
    private readonly PaymentDbContext _db = new(new DbContextOptionsBuilder<PaymentDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPublishEndpoint _bus = Substitute.For<IPublishEndpoint>();
    private readonly IMakutaClient _makuta = Substitute.For<IMakutaClient>();
    private readonly IStripeRefunds _stripe = Substitute.For<IStripeRefunds>();
    private readonly Guid _appointment = Guid.NewGuid(), _doctor = Guid.NewGuid(), _patient = Guid.NewGuid();

    public CancellationRefundsTests()
    {
        _stripe.RefundAsync(default!, default, default!, default).ReturnsForAnyArgs(new StripeRefundResult(true, "re_1", null));
        _makuta.PayOutAsync(default!, default, default!, default, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(true, "mk-900", null));
    }

    private CancellationRefunds Refunds => new(_db, _makuta, _stripe, _bus,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Makuta:ClientId"] = "client",
        }).Build(), NullLogger<CancellationRefunds>.Instance);

    private AppointmentCancelledEvent Cancelled(CancelledBy by = CancelledBy.Patient, int percent = 100, bool wasPaid = true) =>
        new(_appointment, _doctor, _patient, by, percent, wasPaid, new DateTime(2026, 11, 2, 9, 0, 0), null, DateTime.UtcNow);

    // The booking's Pending row ($30, LandaDoc keeps $3), optionally followed by a payment
    private Models.Payment Booking()
    {
        var pending = new Models.Payment
        {
            AppointmentId = _appointment, DoctorId = _doctor, PatientId = _patient,
            GrossAmount = 30m, PlatformFee = 3m, NetAmount = 27m, Status = PaymentStatus.Pending,
            CreatedAt = DateTime.UtcNow.AddMinutes(-10),
        };
        _db.Payments.Add(pending);
        _db.SaveChanges();
        return pending;
    }

    private Models.Payment Paid(PaymentProvider provider, string providerRef)
    {
        var pending = Booking();
        var paid = new Models.Payment
        {
            AppointmentId = _appointment, DoctorId = _doctor, PatientId = _patient,
            GrossAmount = 30m, PlatformFee = 3m, NetAmount = 27m, Status = PaymentStatus.Completed,
            Provider = provider, ProviderRef = providerRef, CreatedAt = DateTime.UtcNow.AddMinutes(-5),
        };
        _db.Payments.Add(paid);
        if (provider == PaymentProvider.Makuta)
            _db.MobileMoneyAttempts.Add(new MobileMoneyAttempt
            {
                PaymentId = pending.Id, Reference = $"{pending.Id:N}_{Guid.NewGuid():N}", ProviderTransactionId = providerRef,
                Operator = MobileMoneyOperator.Mpesa, PhoneNumber = "0810000001", PayerName = "Ruth Ilunga",
                Amount = 30m, ResolvedAt = DateTime.UtcNow, Outcome = "TS",
            });
        _db.SaveChanges();
        return paid;
    }

    [Theory]
    [InlineData(72, 100)]
    [InlineData(48, 100)]
    [InlineData(47.5, 50)]
    [InlineData(24, 50)]
    [InlineData(23.9, 0)]
    [InlineData(0.1, 0)]
    [InlineData(-1, 0)]
    public void Patient_refund_depends_on_how_long_before(double hoursBefore, int expected)
    {
        var slot = new DateTime(2026, 11, 2, 9, 0, 0);
        Assert.Equal(expected, CancellationPolicy.RefundPercent(CancelledBy.Patient, slot, slot.AddHours(-hoursBefore)));
    }

    [Theory]
    [InlineData(72)]
    [InlineData(1)]
    [InlineData(-1)]
    public void Doctor_cancelling_always_refunds_everything(double hoursBefore)
    {
        var slot = new DateTime(2026, 11, 2, 9, 0, 0);
        Assert.Equal(100, CancellationPolicy.RefundPercent(CancelledBy.Doctor, slot, slot.AddHours(-hoursBefore)));
    }

    [Fact]
    public void Shares_round_to_the_cent()
    {
        Assert.Equal(7.53m, CancellationPolicy.Share(15.05m, 50));
        Assert.Equal(15.05m, CancellationPolicy.Share(15.05m, 100));
        Assert.Equal(0m, CancellationPolicy.Share(15.05m, 0));
    }

    [Fact]
    public async Task Unpaid_booking_is_closed_and_its_waiting_claim_cancelled()
    {
        var pending = Booking();
        _db.InsuranceClaims.Add(new InsuranceClaim { PaymentId = pending.Id, AppointmentId = _appointment, DoctorId = _doctor, PatientId = _patient, Amount = 30m });
        _db.SaveChanges();

        await Refunds.HandleCancellationAsync(Cancelled(wasPaid: false));

        var latest = await _db.Payments.OrderByDescending(p => p.CreatedAt).FirstAsync();
        Assert.Equal(PaymentStatus.Failed, latest.Status);
        Assert.Equal(CancellationRefunds.CancelledRef(_appointment), latest.ProviderRef);
        Assert.Equal(InsuranceClaimStatus.Cancelled, (await _db.InsuranceClaims.SingleAsync()).Status);
        Assert.Empty(_db.Refunds);
    }

    [Fact]
    public async Task Card_payment_cancelled_between_48_and_24_hours_refunds_half_through_Stripe()
    {
        Paid(PaymentProvider.Stripe, "pi_123");

        await Refunds.HandleCancellationAsync(Cancelled(percent: 50));

        await _stripe.Received(1).RefundAsync("pi_123", 15m, Arg.Any<string>(), Arg.Any<CancellationToken>());
        var refund = await _db.Refunds.SingleAsync();
        Assert.Equal(RefundStatus.Completed, refund.Status);
        Assert.Equal(15m, refund.Amount);
        Assert.Equal("re_1", refund.ProviderRef);
        var row = await _db.Payments.SingleAsync(p => p.Status == PaymentStatus.Refunded);
        Assert.Equal(15m, row.GrossAmount);
        Assert.Equal(1.5m, row.PlatformFee);
        Assert.Equal(13.5m, row.NetAmount);
        await _bus.Received(1).Publish(Arg.Is<RefundCompletedEvent>(e => e.Amount == 15m && e.Provider == PaymentProvider.Stripe), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Stripe_refusing_leaves_the_refund_for_an_admin()
    {
        Paid(PaymentProvider.Stripe, "pi_123");
        _stripe.RefundAsync(default!, default, default!, default).ReturnsForAnyArgs(new StripeRefundResult(false, null, "charge disputed"));

        await Refunds.HandleCancellationAsync(Cancelled(by: CancelledBy.Doctor));

        var refund = await _db.Refunds.SingleAsync();
        Assert.Equal(RefundStatus.ToSendByHand, refund.Status);
        Assert.Contains("charge disputed", refund.Note);
        await _bus.DidNotReceive().Publish(Arg.Any<RefundCompletedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Mobile_money_is_sent_back_to_the_number_that_paid()
    {
        Paid(PaymentProvider.Makuta, "PD123");

        await Refunds.HandleCancellationAsync(Cancelled(percent: 100));

        var refund = await _db.Refunds.SingleAsync();
        Assert.Equal(RefundStatus.Processing, refund.Status);
        Assert.StartsWith("rf_", refund.Reference);
        Assert.Equal("mk-900", refund.ProviderRef);
        await _makuta.Received(1).PayOutAsync(refund.Reference!, 30m, "0810000001", MobileMoneyOperator.Mpesa,
            Arg.Any<string>(), Arg.Any<CancellationToken>());

        // Makuta confirms the transfer
        var outcome = await Refunds.ApplyPayOutOutcomeAsync(refund.Reference!, "mk-900", "TS", null, "test");

        Assert.Equal(SettlementOutcome.Recorded, outcome);
        Assert.Equal(RefundStatus.Completed, (await _db.Refunds.SingleAsync()).Status);
        await _bus.Received(1).Publish(Arg.Is<RefundCompletedEvent>(e => e.Amount == 30m), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_transfer_goes_to_the_admins()
    {
        Paid(PaymentProvider.Makuta, "PD123");
        await Refunds.HandleCancellationAsync(Cancelled());
        var reference = (await _db.Refunds.SingleAsync()).Reference!;

        await Refunds.ApplyPayOutOutcomeAsync(reference, "mk-900", "TF", "Insufficient balance", "test");

        var refund = await _db.Refunds.SingleAsync();
        Assert.Equal(RefundStatus.ToSendByHand, refund.Status);
        Assert.Contains("Insufficient balance", refund.Note);
    }

    [Fact]
    public async Task Mobile_money_without_the_paying_number_goes_to_the_admins()
    {
        Paid(PaymentProvider.Makuta, "PD123");
        _db.MobileMoneyAttempts.Single().PhoneNumber = null;   // paid before numbers were recorded
        _db.SaveChanges();

        await Refunds.HandleCancellationAsync(Cancelled());

        Assert.Equal(RefundStatus.ToSendByHand, (await _db.Refunds.SingleAsync()).Status);
        await _makuta.DidNotReceiveWithAnyArgs().PayOutAsync(default!, default, default!, default, default!, default);
    }

    [Fact]
    public async Task Makuta_refusing_the_transfer_leaves_it_for_an_admin()
    {
        Paid(PaymentProvider.Makuta, "PD123");
        _makuta.PayOutAsync(default!, default, default!, default, default!, default)
            .ReturnsForAnyArgs(new MakutaStartResult(false, null, "Insufficient balance"));

        await Refunds.HandleCancellationAsync(Cancelled());

        var refund = await _db.Refunds.SingleAsync();
        Assert.Equal(RefundStatus.ToSendByHand, refund.Status);
        Assert.Equal("Makuta: Insufficient balance", refund.Note);
    }

    [Fact]
    public async Task Cancelling_under_24_hours_refunds_nothing()
    {
        Paid(PaymentProvider.Stripe, "pi_123");

        await Refunds.HandleCancellationAsync(Cancelled(percent: 0));

        Assert.Empty(_db.Refunds);
        Assert.DoesNotContain(_db.Payments, p => p.Status == PaymentStatus.Refunded);
        await _stripe.DidNotReceiveWithAnyArgs().RefundAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task Insurance_claim_is_voided_and_nobody_is_refunded()
    {
        var pending = Booking();
        var claim = new InsuranceClaim
        {
            PaymentId = pending.Id, AppointmentId = _appointment, DoctorId = _doctor, PatientId = _patient,
            Amount = 30m, Status = InsuranceClaimStatus.Approved,
        };
        _db.InsuranceClaims.Add(claim);
        _db.Payments.Add(new Models.Payment
        {
            AppointmentId = _appointment, DoctorId = _doctor, PatientId = _patient, GrossAmount = 30m, PlatformFee = 3m, NetAmount = 27m,
            Status = PaymentStatus.Completed, Provider = PaymentProvider.Insurance, ProviderRef = $"claim_{claim.Id:N}",
        });
        _db.SaveChanges();

        await Refunds.HandleCancellationAsync(Cancelled(percent: 0));   // late, but insurance is never billed

        Assert.Equal(InsuranceClaimStatus.Cancelled, (await _db.InsuranceClaims.SingleAsync()).Status);
        Assert.Contains(_db.Payments, p => p.Status == PaymentStatus.Refunded && p.Provider == PaymentProvider.Insurance);
        Assert.Empty(_db.Refunds);
    }

    [Fact]
    public async Task A_redelivered_cancellation_refunds_once()
    {
        Paid(PaymentProvider.Stripe, "pi_123");

        await Refunds.HandleCancellationAsync(Cancelled());
        await Refunds.HandleCancellationAsync(Cancelled());

        Assert.Single(_db.Refunds);
        Assert.Single(_db.Payments.Where(p => p.Status == PaymentStatus.Refunded));
        await _stripe.ReceivedWithAnyArgs(1).RefundAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task Paid_while_the_cancellation_was_on_its_way_is_refunded_in_full()
    {
        Paid(PaymentProvider.Stripe, "pi_123");

        // The patient cancelled an unpaid booking under 24 h before; the card payment landed meanwhile
        await Refunds.HandleCancellationAsync(Cancelled(percent: 0, wasPaid: false));

        Assert.Equal(30m, (await _db.Refunds.SingleAsync()).Amount);
    }

    [Fact]
    public async Task Mobile_money_approved_after_the_cancellation_is_refunded_not_confirmed()
    {
        var pending = Booking();
        var reference = $"{pending.Id:N}_{Guid.NewGuid():N}";
        _db.MobileMoneyAttempts.Add(new MobileMoneyAttempt
        {
            PaymentId = pending.Id, Reference = reference, Operator = MobileMoneyOperator.Orange,
            PhoneNumber = "0890000000", PayerName = "Ruth Ilunga", Amount = 30m,
        });
        _db.SaveChanges();
        await Refunds.HandleCancellationAsync(Cancelled(wasPaid: false));

        var settlement = new MobileMoneySettlement(_db, _bus, Refunds, NullLogger<MobileMoneySettlement>.Instance);
        await settlement.ApplyAsync(reference, "PD777", "TS", null, "test");

        var refund = await _db.Refunds.SingleAsync();
        Assert.Equal(30m, refund.Amount);
        Assert.Equal("0890000000", refund.PhoneNumber);
        await _bus.DidNotReceive().Publish(Arg.Any<PaymentCompletedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Doctor_balance_drops_by_the_refunded_share()
    {
        Paid(PaymentProvider.Stripe, "pi_123");
        await Refunds.HandleCancellationAsync(Cancelled(percent: 50));

        var balance = await new DoctorBalances(_db).ForDoctorAsync(_doctor);

        Assert.Equal(13.5m, balance.Earned);   // 27 earned, 13.50 of it refunded
    }

    [Fact]
    public async Task An_admin_can_mark_a_refund_sent_by_hand()
    {
        Paid(PaymentProvider.Makuta, "PD123");
        _db.MobileMoneyAttempts.Single().PhoneNumber = null;
        _db.SaveChanges();
        await Refunds.HandleCancellationAsync(Cancelled());
        var refund = await _db.Refunds.SingleAsync();
        var admin = Guid.NewGuid();

        await Refunds.MarkSentByHandAsync(refund, admin, "MP-55", "Sent from the Makuta account");

        Assert.Equal(RefundStatus.Completed, refund.Status);
        Assert.Equal(admin, refund.CompletedByAdminId);
        Assert.Equal("MP-55", refund.ProviderRef);
        await _bus.Received(1).Publish(Arg.Any<RefundCompletedEvent>(), Arg.Any<CancellationToken>());
    }
}
