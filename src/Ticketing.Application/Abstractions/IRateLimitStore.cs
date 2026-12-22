namespace Ticketing.Application.Abstractions;

/// <summary>
/// The outcome of asking for permits from a rate-limit window.
/// </summary>
/// <param name="Allowed">Whether the permits were granted.</param>
/// <param name="Limit">The window's permit limit, for the <c>RateLimit-Limit</c> header.</param>
/// <param name="Remaining">
/// Permits left in the current window after this decision, for <c>RateLimit-Remaining</c>.
/// </param>
/// <param name="RetryAfter">
/// How long until enough permits free up, for <c>Retry-After</c> and <c>RateLimit-Reset</c>.
/// </param>
public sealed record RateLimitDecision(
    bool Allowed,
    int Limit,
    int Remaining,
    TimeSpan RetryAfter);

/// <summary>
/// Shared rate-limit counters (spec section 5).
/// </summary>
/// <remarks>
/// A port because the counters have to be shared across API instances for a limit to mean
/// anything: two instances each counting to 600 lets a client make 1,200 requests a minute. The
/// Redis implementation is the real one; an in-process implementation stands in when no Redis is
/// configured, and is honest about being per-instance rather than pretending otherwise.
///
/// Deciding and recording happen in one round trip, for the same reason inventory does
/// (invariant 1): a read-then-write lets two concurrent requests both see the last permit.
/// </remarks>
public interface IRateLimitStore
{
    /// <summary>Asks for permits from a window, consuming them if they are available.</summary>
    /// <param name="key">
    /// Identifies the window: the policy and the partition it applies to, already composed.
    /// </param>
    /// <param name="permitLimit">How many permits the window allows.</param>
    /// <param name="window">How long the window lasts.</param>
    /// <param name="permits">How many permits this request needs.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The decision, and the numbers the response headers report.</returns>
    /// <remarks>
    /// Must never throw for an infrastructure fault. A limiter that fails closed turns a Redis
    /// blip into a total outage, and one that throws turns it into a 500 on every endpoint; the
    /// implementations allow the request and say so in the log instead. The in-app limiter
    /// protects fairness between legitimate clients, and spec section 5 puts volumetric defence
    /// at the reverse proxy, so failing open loses the lesser guarantee.
    /// </remarks>
    Task<RateLimitDecision> TryAcquireAsync(
        string key,
        int permitLimit,
        TimeSpan window,
        int permits,
        CancellationToken cancellationToken);
}
