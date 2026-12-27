using System.Threading.RateLimiting;
using Ticketing.Application.Abstractions;

namespace Ticketing.Api.RateLimiting;

/// <summary>
/// A <see cref="RateLimiter"/> whose counter lives in <see cref="IRateLimitStore"/>, so the limit
/// holds across every API instance (spec section 5).
/// </summary>
/// <remarks>
/// This is the seam chosen over a third-party Redis limiter package: the framework keeps its
/// partitioning, its middleware and its metrics, and only the counter moves.
///
/// <see cref="AttemptAcquireCore"/> always reports failure, which is correct rather than lazy. It
/// is the synchronous path and the counter is a network round trip away; blocking on it would put
/// a Redis call on the request thread, which CLAUDE.md forbids outright. ASP.NET Core's
/// rate-limiting middleware tries the synchronous path and falls through to
/// <see cref="AcquireAsyncCore"/>, so the decision is always made there.
/// <c>RateLimitingTests.Allowed_RequestsAreNotRejected</c> pins that: if a framework version ever
/// stopped falling through, every request would be refused, which is too total a failure to leave
/// resting on an assumption about someone else's code.
/// </remarks>
/// <param name="store">Where the counter lives.</param>
/// <param name="httpContextAccessor">
/// Used to write the <c>RateLimit-*</c> headers onto the response being decided. The limiter
/// outlives any one request, but it only ever runs inside one, so the accessor's current context
/// is this request's. The framework surfaces a lease to the application only on rejection, and
/// the spec wants these headers on every response, so there is nowhere else to put them.
/// </param>
/// <param name="key">The composed key identifying this partition's window.</param>
/// <param name="settings">The limit to apply.</param>
internal sealed class StoreBackedRateLimiter(
    IRateLimitStore store,
    IHttpContextAccessor httpContextAccessor,
    string key,
    RateLimitPolicySettings settings) : RateLimiter
{
    /// <summary>
    /// Never idle, so the framework keeps the limiter rather than evicting and rebuilding it.
    /// </summary>
    /// <remarks>
    /// There is no per-instance state worth collecting — the counter is in Redis — so eviction
    /// would only churn allocations. Null means "do not track idleness".
    /// </remarks>
    public override TimeSpan? IdleDuration => null;

    /// <inheritdoc />
    public override RateLimiterStatistics? GetStatistics() => null;

    /// <inheritdoc />
    protected override RateLimitLease AttemptAcquireCore(int permitCount) =>
        new StoreLease(acquired: false, TimeSpan.Zero);

    /// <inheritdoc />
    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(
        int permitCount,
        CancellationToken cancellationToken)
    {
        if (settings.Concurrent)
        {
            return await EnterAsync(cancellationToken).ConfigureAwait(false);
        }

        var decision = await store
            .TryAcquireAsync(
                key,
                settings.PermitLimit,
                settings.Window,
                permitCount,
                cancellationToken)
            .ConfigureAwait(false);

        if (httpContextAccessor.HttpContext is { } httpContext)
        {
            RateLimitingExtensions.WriteHeaders(httpContext, decision);
        }

        return new StoreLease(decision.Allowed, decision.RetryAfter);
    }

    private async ValueTask<RateLimitLease> EnterAsync(CancellationToken cancellationToken)
    {
        var leaseId = Guid.CreateVersion7();

        var decision = await store
            .TryEnterAsync(key, leaseId, settings.PermitLimit, settings.Window, cancellationToken)
            .ConfigureAwait(false);

        if (httpContextAccessor.HttpContext is { } httpContext)
        {
            RateLimitingExtensions.WriteHeaders(httpContext, decision);
        }

        return new StoreLease(
            decision.Allowed,
            decision.RetryAfter,
            decision.Allowed ? () => store.Leave(key, leaseId) : null);
    }

    /// <summary>A lease carrying the retry interval, under the framework's well-known name.</summary>
    /// <remarks>
    /// The middleware disposes it when the request ends, including when the client disconnects or
    /// the endpoint throws, which is what gives a concurrent request's place back.
    /// </remarks>
    private sealed class StoreLease(bool acquired, TimeSpan retryAfter, Action? release = null)
        : RateLimitLease
    {
        private Action? _release = release;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref _release, null)?.Invoke();
            }

            base.Dispose(disposing);
        }

        public override bool IsAcquired => acquired;

        public override IEnumerable<string> MetadataNames => [MetadataName.RetryAfter.Name];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            if (string.Equals(metadataName, MetadataName.RetryAfter.Name, StringComparison.Ordinal))
            {
                metadata = retryAfter;

                return true;
            }

            metadata = null;

            return false;
        }
    }
}
