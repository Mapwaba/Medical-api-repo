using LandaDoc.Payment.Data;
using LandaDoc.Payment.Models;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.Events;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LandaDoc.Payment.Tests;

// A callback that never arrived: the reconciliation job looks the transaction up at Makuta
public class MobileMoneyReconciliationTests
{
    private readonly IMakutaClient _makuta = Substitute.For<IMakutaClient>();
    private readonly IPublishEndpoint _bus = Substitute.For<IPublishEndpoint>();
    private readonly ServiceProvider _services;

    public MobileMoneyReconciliationTests()
    {
        var dbName = Guid.NewGuid().ToString();
        _services = new ServiceCollection()
            .AddDbContext<PaymentDbContext>(o => o.UseInMemoryDatabase(dbName))
            .AddSingleton(_makuta)
            .AddSingleton(_bus)
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddScoped<MobileMoneySettlement>()
            .AddScoped<CancellationRefunds>()
            .AddSingleton(Substitute.For<IStripeRefunds>())
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();
        // Anything not set up below is unknown to Makuta
        _makuta.GetTransactionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MakutaLookupResult(false, null, null, null, "not found"));
    }

    private MobileMoneyReconciliationService Job() => new(
        _services.GetRequiredService<IServiceScopeFactory>(),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Makuta:ReconcileAfterSeconds"] = "60",
            ["Makuta:ReconcileForHours"] = "24",
        }).Build(),
        NullLogger<MobileMoneyReconciliationService>.Instance);

    private MobileMoneyAttempt Prompt(TimeSpan age, string? providerId = "mk-777")
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
        var payment = new Models.Payment
        {
            AppointmentId = Guid.NewGuid(), DoctorId = Guid.NewGuid(), PatientId = Guid.NewGuid(),
            GrossAmount = 50m, PlatformFee = 5m, NetAmount = 45m,
        };
        var attempt = new MobileMoneyAttempt
        {
            PaymentId = payment.Id,
            Reference = $"{payment.Id:N}_{Guid.NewGuid():N}",
            ProviderTransactionId = providerId,
            CreatedAt = DateTime.UtcNow - age,
        };
        db.Payments.Add(payment);
        db.MobileMoneyAttempts.Add(attempt);
        db.SaveChanges();
        return attempt;
    }

    private PaymentDbContext Db() => _services.CreateScope().ServiceProvider.GetRequiredService<PaymentDbContext>();

    [Fact]
    public async Task A_payment_Makuta_completed_is_recorded_without_a_callback()
    {
        var attempt = Prompt(TimeSpan.FromMinutes(5));
        _makuta.GetTransactionAsync("mk-777", Arg.Any<CancellationToken>())
            .Returns(new MakutaLookupResult(true, "TS", "mk-777", attempt.Reference, null));

        var recorded = await Job().SweepAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(1, recorded);
        var db = Db();
        Assert.Equal(PaymentStatus.Completed, (await db.Payments.SingleAsync(p => p.ProviderRef == "mk-777")).Status);
        Assert.NotNull((await db.MobileMoneyAttempts.SingleAsync()).ResolvedAt);
        await _bus.Received(1).Publish(Arg.Any<PaymentCompletedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_payment_still_in_progress_is_asked_about_again_later()
    {
        var attempt = Prompt(TimeSpan.FromMinutes(5));
        _makuta.GetTransactionAsync("mk-777", Arg.Any<CancellationToken>())
            .Returns(new MakutaLookupResult(true, "TP", "mk-777", attempt.Reference, null));

        var recorded = await Job().SweepAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(0, recorded);
        var saved = await Db().MobileMoneyAttempts.SingleAsync();
        Assert.Null(saved.ResolvedAt);
        Assert.NotNull(saved.LastCheckedAt);
    }

    [Fact]
    public async Task Our_reference_is_tried_when_Makutas_id_isnt_known()
    {
        var attempt = Prompt(TimeSpan.FromMinutes(5), providerId: null);
        _makuta.GetTransactionAsync(attempt.Reference, Arg.Any<CancellationToken>())
            .Returns(new MakutaLookupResult(true, "TF", "mk-778", attempt.Reference, "Annulé"));

        var recorded = await Job().SweepAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(1, recorded);
        Assert.Equal(PaymentStatus.Failed, (await Db().Payments.SingleAsync(p => p.ProviderRef == "mk-778")).Status);
    }

    [Fact]
    public async Task Prompts_too_new_or_too_old_are_left_alone()
    {
        Prompt(TimeSpan.FromSeconds(10));   // the patient may still be approving it
        Prompt(TimeSpan.FromDays(2));       // long expired

        await Job().SweepAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

        await _makuta.DidNotReceiveWithAnyArgs().GetTransactionAsync(default!, default);
    }

    [Fact]
    public async Task A_payment_a_callback_already_recorded_is_not_recorded_again()
    {
        var attempt = Prompt(TimeSpan.FromMinutes(5));
        using (var scope = _services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<MobileMoneySettlement>()
                .ApplyAsync(attempt.Reference, "mk-777", "TS", null, "callback");

        await Job().SweepAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

        await _makuta.DidNotReceiveWithAnyArgs().GetTransactionAsync(default!, default);   // resolved: not asked about
        Assert.Equal(1, await Db().Payments.CountAsync(p => p.ProviderRef == "mk-777"));
    }

    [Fact]
    public async Task A_refund_transfer_Makuta_completed_is_recorded()
    {
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
            db.Refunds.Add(new Refund
            {
                AppointmentId = Guid.NewGuid(), Amount = 30m, Provider = PaymentProvider.Makuta, Status = RefundStatus.Processing,
                Reference = "rf_abc_1", ProviderRef = "mk-r1",
            });
            db.SaveChanges();
        }
        _makuta.GetTransactionAsync("mk-r1", Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(true, "TS", "mk-r1", "rf_abc_1", null));

        var recorded = await Job().SweepAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(1, recorded);
        Assert.Equal(RefundStatus.Completed, (await Db().Refunds.SingleAsync()).Status);
    }
}
