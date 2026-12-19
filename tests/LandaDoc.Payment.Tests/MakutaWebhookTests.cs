using System.Text;
using LandaDoc.Payment.Controllers;
using LandaDoc.Payment.Data;
using LandaDoc.Payment.Models;
using LandaDoc.Payment.Services;
using LandaDoc.Shared.Models;
using MassTransit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LandaDoc.Payment.Tests;

// Makuta's callback isn't signed: only its txnId is used, and the outcome recorded is Makuta's record
public class MakutaWebhookTests
{
    private readonly PaymentDbContext _db = new(new DbContextOptionsBuilder<PaymentDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPublishEndpoint _bus = Substitute.For<IPublishEndpoint>();
    private readonly IMakutaClient _makuta = Substitute.For<IMakutaClient>();

    private CancellationRefunds Refunds => new(_db, _makuta, Substitute.For<IStripeRefunds>(), _bus,
        new ConfigurationBuilder().Build(), NullLogger<CancellationRefunds>.Instance);

    private async Task<IActionResult> PostAsync(string body)
    {
        var http = new DefaultHttpContext();
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var controller = new PaymentsController(_db, new ConfigurationBuilder().Build(), _bus, _makuta, Refunds, NullLogger<PaymentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
        return await controller.MakutaWebhook(new MobileMoneySettlement(_db, _bus, Refunds, NullLogger<MobileMoneySettlement>.Instance), CancellationToken.None);
    }

    private MobileMoneyAttempt PendingPrompt(string? makutaId = "mk-1")
    {
        var payment = new Models.Payment { AppointmentId = Guid.NewGuid(), GrossAmount = 50m, NetAmount = 45m, PlatformFee = 5m };
        var attempt = new MobileMoneyAttempt { PaymentId = payment.Id, Reference = $"{payment.Id:N}_{Guid.NewGuid():N}", ProviderTransactionId = makutaId, Operator = MobileMoneyOperator.Mpesa };
        _db.Payments.Add(payment);
        _db.MobileMoneyAttempts.Add(attempt);
        _db.SaveChanges();
        return attempt;
    }

    // The collection's callback body
    private static string Callback(string txnId, string status) =>
        $$"""{"scope":"ctob","status":"{{status}}","message":"eg. Payment processed successfully...","txnId":"{{txnId}}","callbackReference":"xxxxxxxxxx"}""";

    [Fact]
    public async Task A_callback_is_recorded_once_Makutas_record_confirms_it()
    {
        var attempt = PendingPrompt();
        _makuta.GetTransactionAsync("mk-1", Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(true, "TS", "mk-1", attempt.Reference, null));

        var result = await PostAsync(Callback("mk-1", "TS"));

        Assert.IsType<OkObjectResult>(result);
        var row = await _db.Payments.SingleAsync(p => p.ProviderRef == "mk-1");
        Assert.Equal(PaymentStatus.Completed, row.Status);
        Assert.Equal(PaymentProvider.Makuta, row.Provider);
        Assert.NotNull((await _db.MobileMoneyAttempts.SingleAsync()).ResolvedAt);
    }

    [Fact]
    public async Task A_callback_that_lies_records_what_Makuta_says()
    {
        var attempt = PendingPrompt();
        _makuta.GetTransactionAsync("mk-1", Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(true, "TF", "mk-1", attempt.Reference, "Solde insuffisant"));

        await PostAsync(Callback("mk-1", "TS"));   // someone claims it was paid

        Assert.Equal(PaymentStatus.Failed, (await _db.Payments.SingleAsync(p => p.ProviderRef == "mk-1")).Status);
    }

    [Fact]
    public async Task A_pending_transaction_records_nothing_yet()
    {
        var attempt = PendingPrompt();
        _makuta.GetTransactionAsync("mk-1", Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(true, "TP", "mk-1", attempt.Reference, null));

        await PostAsync(Callback("mk-1", "TS"));

        Assert.Equal(1, await _db.Payments.CountAsync());
        Assert.Null((await _db.MobileMoneyAttempts.SingleAsync()).ResolvedAt);
    }

    [Fact]
    public async Task A_callback_Makuta_doesnt_confirm_records_nothing()
    {
        PendingPrompt();
        _makuta.GetTransactionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(false, null, null, null, "not found"));

        var result = await PostAsync(Callback("mk-1", "TS"));

        Assert.IsType<OkResult>(result);
        Assert.Equal(1, await _db.Payments.CountAsync());   // just the Pending row
        Assert.Null((await _db.MobileMoneyAttempts.SingleAsync()).ResolvedAt);   // left for reconciliation
    }

    [Fact]
    public async Task A_prompt_without_Makutas_id_is_found_through_Makutas_reference()
    {
        var attempt = PendingPrompt(makutaId: null);
        _makuta.GetTransactionAsync("mk-7", Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(true, "TS", "mk-7", attempt.Reference, null));

        await PostAsync(Callback("mk-7", "TS"));

        Assert.Equal(PaymentStatus.Completed, (await _db.Payments.SingleAsync(p => p.ProviderRef == "mk-7")).Status);
    }

    [Fact]
    public async Task A_transaction_that_isnt_ours_records_nothing()
    {
        PendingPrompt();
        _makuta.GetTransactionAsync("other", Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(true, "TS", "other", "1747048220", null));

        var result = await PostAsync(Callback("other", "TS"));

        Assert.IsType<OkResult>(result);
        Assert.Equal(1, await _db.Payments.CountAsync());
    }

    [Fact]
    public async Task Makutas_id_pointing_at_another_reference_is_ignored()
    {
        PendingPrompt();
        var other = PendingPrompt(makutaId: "mk-2");
        // mk-1 belongs to the first prompt, but Makuta's record names the second one
        _makuta.GetTransactionAsync("mk-1", Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(true, "TS", "mk-1", other.Reference, null));

        await PostAsync(Callback("mk-1", "TS"));

        Assert.DoesNotContain(_db.Payments, p => p.Status == PaymentStatus.Completed);
    }

    [Fact]
    public async Task A_repeated_callback_is_recorded_once()
    {
        var attempt = PendingPrompt();
        _makuta.GetTransactionAsync("mk-1", Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(true, "TS", "mk-1", attempt.Reference, null));

        await PostAsync(Callback("mk-1", "TS"));
        await PostAsync(Callback("mk-1", "TS"));

        Assert.Equal(1, await _db.Payments.CountAsync(p => p.ProviderRef == "mk-1"));
        await _bus.Received(1).Publish(Arg.Any<Shared.Events.PaymentCompletedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refund_transfer_callback_completes_the_refund()
    {
        var refund = new Refund
        {
            AppointmentId = Guid.NewGuid(), Amount = 30m, Provider = PaymentProvider.Makuta, Status = RefundStatus.Processing,
            Reference = $"rf_{Guid.NewGuid():N}_1", ProviderRef = "mk-r1",
        };
        _db.Refunds.Add(refund);
        _db.SaveChanges();
        _makuta.GetTransactionAsync("mk-r1", Arg.Any<CancellationToken>()).Returns(new MakutaLookupResult(true, "TS", "mk-r1", refund.Reference, null));

        await PostAsync(Callback("mk-r1", "TS").Replace("ctob", "btoc"));

        Assert.Equal(RefundStatus.Completed, (await _db.Refunds.SingleAsync()).Status);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"status":"TS"}""")]
    public async Task Nonsense_is_refused(string body) =>
        Assert.IsType<BadRequestResult>(await PostAsync(body));
}
