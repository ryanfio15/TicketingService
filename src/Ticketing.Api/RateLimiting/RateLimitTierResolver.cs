using Microsoft.Extensions.Caching.Memory;
using Ticketing.Application.Channels;

namespace Ticketing.Api.RateLimiting;

/// <summary>
/// Finds the rate-limit tier a channel-scoped caller belongs to (spec section 5).
/// </summary>
/// <remarks>
/// Spec section 5 keeps per-partner overrides on the record rather than in the token, so a tier
/// change takes effect without reissuing credentials. That means a lookup, and the limiter runs
/// before everything else on every request, so the lookup is cached for 60 seconds — the same
/// window spec section 13 gives the disabled-user check, and for the same reason: the data
/// changes rarely and the read is on the hot path.
///
/// The consequence is stated rather than hidden: raising a reseller's tier can take up to a
/// minute to apply across instances. For a fairness limit that is the right trade. If it ever
/// needs to be immediate, the eviction hook belongs on the channel update, not a shorter TTL.
/// </remarks>
/// <param name="channels">The Channels module's policy lookup.</param>
/// <param name="cache">Per-instance cache.</param>
public sealed class RateLimitTierResolver(IChannelGuard channels, IMemoryCache cache)
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);

    /// <summary>Reads the tier for a caller's channel.</summary>
    /// <param name="organizationId">The caller's organization.</param>
    /// <param name="channelId">The caller's channel, or null.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tier name, or null for the default limits.</returns>
    public async ValueTask<string?> ResolveAsync(
        Guid organizationId,
        Guid? channelId,
        CancellationToken cancellationToken)
    {
        if (channelId is not { } id || organizationId == Guid.Empty)
        {
            return null;
        }

        if (cache.TryGetValue<string?>(CacheKey(id), out var cached))
        {
            return cached;
        }

        var policy = await channels
            .ResolveAsync(organizationId, id, cancellationToken)
            .ConfigureAwait(false);

        // A channel that does not resolve gets the default limits rather than an error. The
        // request is about to be refused by the cart path anyway, and refusing it here would
        // report a rate limit for what is actually a bad token.
        var tier = policy.IsSuccess ? policy.Value?.RateLimitTier : null;

        cache.Set(CacheKey(id), tier, CacheFor);

        return tier;
    }

    private static string CacheKey(Guid channelId) => $"ratelimit:tier:{channelId}";
}
