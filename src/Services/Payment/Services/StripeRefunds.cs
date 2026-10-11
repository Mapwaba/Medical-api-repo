using Stripe;

namespace LandaDoc.Payment.Services;

public record StripeRefundResult(bool Success, string? RefundId, string? Error);

// Card refunds through Stripe, behind an interface so the refund logic can be tested without Stripe
public interface IStripeRefunds
{
    // Refunds part or all of a card payment, by its PaymentIntent id (the ledger's ProviderRef)
    Task<StripeRefundResult> RefundAsync(string paymentIntentId, decimal amount, string refundId, CancellationToken ct = default);
}

public class StripeRefunds : IStripeRefunds
{
    public async Task<StripeRefundResult> RefundAsync(string paymentIntentId, decimal amount, string refundId, CancellationToken ct = default)
    {
        try
        {
            var refund = await new RefundService().CreateAsync(new RefundCreateOptions
            {
                PaymentIntent = paymentIntentId,
                Amount = (long)Math.Round(amount * 100, MidpointRounding.AwayFromZero),
                Reason = RefundReasons.RequestedByCustomer,
                Metadata = new Dictionary<string, string> { ["refund_id"] = refundId },
            }, new RequestOptions { IdempotencyKey = $"refund_{refundId}" }, ct);
            // "pending" is normal for some cards: Stripe completes it on its own
            return refund.Status is "succeeded" or "pending"
                ? new StripeRefundResult(true, refund.Id, null)
                : new StripeRefundResult(false, refund.Id, $"Stripe refund {refund.Status}");
        }
        catch (StripeException ex)
        {
            return new StripeRefundResult(false, null, ex.StripeError?.Message ?? ex.Message);
        }
    }
}
