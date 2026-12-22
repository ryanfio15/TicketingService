using Ticketing.Application.Abstractions;

namespace Ticketing.Api.RateLimiting;

/// <summary>
/// Resolves the caller's rate-limit tier and parks it on the request, before the limiter runs.
/// </summary>
/// <remarks>
/// The limiter's partition selection is synchronous, and reading a channel's tier is I/O. Doing
/// it here means the lookup is awaited properly instead of blocked on inside
/// <c>GetPartition</c> — which runs on every request and would put a database call on the
/// request thread.
///
/// Must be registered after authentication, because the channel comes from the token, and before
/// <c>UseRateLimiter</c>, because that is what reads the result.
/// </remarks>
/// <param name="next">The next middleware.</param>
public sealed class RateLimitTierMiddleware(RequestDelegate next)
{
    /// <summary>Key the resolved tier is stored under on <see cref="HttpContext.Items"/>.</summary>
    public const string TierItemKey = "ticketing.ratelimit.tier";

    /// <summary>Resolves the tier and continues.</summary>
    /// <param name="context">The current request.</param>
    /// <param name="tenant">The caller's organization and channel, from the token.</param>
    /// <param name="resolver">The cached tier lookup.</param>
    /// <returns>A task that completes when the pipeline does.</returns>
    public async Task InvokeAsync(
        HttpContext context,
        ITenantContext tenant,
        RateLimitTierResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(resolver);

        if (tenant.ChannelId is not null)
        {
            context.Items[TierItemKey] = await resolver
                .ResolveAsync(tenant.OrganizationId, tenant.ChannelId, context.RequestAborted)
                .ConfigureAwait(false);
        }

        await next(context).ConfigureAwait(false);
    }
}
