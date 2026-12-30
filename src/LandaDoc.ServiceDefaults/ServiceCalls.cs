using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace LandaDoc.ServiceDefaults;

// How one LandaDoc service calls another over HTTP (Document, Identity, Payment and Review read
// appointments from Appointment). A single network error or a service restarting shouldn't fail
// the patient's request, so a call that fails for a passing reason (connection refused, timeout,
// 5xx, 429) is tried again: up to 3 more times, waiting a little longer each time. Each try gets
// AttemptTimeout; the whole call, retries included, never goes past `total`. When most calls to
// the other service fail, the circuit breaker stops calling it for a few seconds and fails at
// once instead of making every request wait. Only safe methods (GET, HEAD…) are retried: a POST
// tried twice could do its work twice.
//
// Not for payment providers (MakutaClient): asking Makuta to collect money is not safe to repeat.
public static class ServiceCalls
{
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(20);

    public static IHttpClientBuilder AddServiceCallResilience(this IHttpClientBuilder builder, TimeSpan total)
    {
        // HttpClient's own timeout would cut the retries short: the resilience handler times them instead
        builder.ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan);
        builder.AddStandardResilienceHandler(o =>
        {
            o.Retry.DisableForUnsafeHttpMethods();
            o.AttemptTimeout.Timeout = AttemptTimeout;
            o.TotalRequestTimeout.Timeout = total;
            // The breaker must watch at least twice an attempt's length (checked at startup)
            o.CircuitBreaker.SamplingDuration = AttemptTimeout * 3;
        });
        return builder;
    }
}
