using System.ComponentModel.DataAnnotations;

namespace Ticketing.Api.RateLimiting;

/// <summary>One policy's limit (spec section 5).</summary>
/// <remarks>
/// Normally a permit count over a window. With <see cref="Concurrent"/> set it is instead how many
/// requests may be running at once.
/// </remarks>
public sealed class RateLimitPolicySettings
{
    /// <summary>How many requests the window allows.</summary>
    [Range(1, 1_000_000)]
    public int PermitLimit { get; set; }

    /// <summary>
    /// How long the window lasts, in seconds. For a concurrent limit, how long a request's place is
    /// kept if the instance serving it dies; it must be longer than any request takes.
    /// </summary>
    [Range(1, 3600)]
    public int WindowSeconds { get; set; }

    /// <summary>Whether this limits requests running at once rather than requests per window.</summary>
    public bool Concurrent { get; set; }

    /// <summary>The window as a <see cref="TimeSpan"/>.</summary>
    public TimeSpan Window => TimeSpan.FromSeconds(WindowSeconds);
}

/// <summary>
/// Rate limits, with the spec section 5 defaults and per-tier overrides.
/// </summary>
/// <remarks>
/// The defaults are in code rather than only in appsettings so a host that configures nothing
/// still limits. Configuration overrides them, and a partner's tier overrides that, which is the
/// order spec section 5 describes: "Per-partner overrides are stored on the Partner record and
/// loaded into the limiter partition."
/// </remarks>
public sealed class RateLimitingOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "RateLimiting";

    /// <summary>
    /// Whether limits are enforced. Enabled by default; a host turns it off only to debug.
    /// </summary>
    /// <remarks>
    /// Defaults to true rather than false on purpose. An opt-in limiter is one that is off in
    /// every environment nobody remembered to configure, which is every environment.
    /// </remarks>
    public bool Enabled { get; set; } = true;

    /// <summary>The named policies, keyed by the names in <see cref="RateLimitPolicies"/>.</summary>
    public IDictionary<string, RateLimitPolicySettings> Policies { get; set; } =
        new Dictionary<string, RateLimitPolicySettings>(StringComparer.Ordinal)
        {
            [RateLimitPolicies.Anonymous] = new() { PermitLimit = 60, WindowSeconds = 60 },
            [RateLimitPolicies.Read] = new() { PermitLimit = 600, WindowSeconds = 60 },
            [RateLimitPolicies.Cart] = new() { PermitLimit = 120, WindowSeconds = 60 },
            [RateLimitPolicies.Checkout] = new() { PermitLimit = 30, WindowSeconds = 60 },

            // 20/s with a burst of 50 (spec section 5). A fixed window of one second holding 50
            // permits is the closest honest expression: a gate rush gets its burst, and the
            // sustained rate over any minute cannot exceed 50/s rather than the nominal 20/s.
            // Stated here because the difference is real, and a reader comparing this to the
            // spec table should not have to infer it.
            [RateLimitPolicies.Redeem] = new() { PermitLimit = 50, WindowSeconds = 1 },

            [RateLimitPolicies.Reports] = new()
            {
                PermitLimit = 2,
                WindowSeconds = 120,
                Concurrent = true,
            },
        };

    /// <summary>
    /// Named tiers that replace the defaults for a partner carrying that tier on its channel.
    /// </summary>
    /// <remarks>
    /// Keyed tier name, then policy name. A tier that names no override for a policy falls back
    /// to the default for that policy, so a "bigger reseller" tier only has to state what differs.
    /// </remarks>
    public IDictionary<string, Dictionary<string, RateLimitPolicySettings>> Tiers { get; set; } =
        new Dictionary<string, Dictionary<string, RateLimitPolicySettings>>(StringComparer.Ordinal);

    /// <summary>Resolves a policy's limit for a caller, honouring their tier.</summary>
    /// <param name="policy">The policy name.</param>
    /// <param name="tier">The caller's rate-limit tier, or null for the defaults.</param>
    /// <returns>The limit to apply, or null when the policy is unknown.</returns>
    public RateLimitPolicySettings? Resolve(string policy, string? tier)
    {
        if (tier is not null
            && Tiers.TryGetValue(tier, out var overrides)
            && overrides.TryGetValue(policy, out var tiered))
        {
            return tiered;
        }

        return Policies.TryGetValue(policy, out var settings) ? settings : null;
    }
}

/// <summary>Policy names, mirroring the spec section 5 table.</summary>
public static class RateLimitPolicies
{
    /// <summary>Unauthenticated requests, partitioned by IP.</summary>
    public const string Anonymous = "anonymous";

    /// <summary>Catalog, availability and order lookups.</summary>
    public const string Read = "read";

    /// <summary>Cart and hold operations.</summary>
    public const string Cart = "cart";

    /// <summary>Checkout, refunds and exchanges.</summary>
    public const string Checkout = "checkout";

    /// <summary>Redemption endpoints, partitioned by device.</summary>
    public const string Redeem = "redeem";

    /// <summary>Report endpoints. Limits how many run at once, because each one is expensive.</summary>
    public const string Reports = "reports";

    /// <summary>Every policy name, for validation.</summary>
    public static readonly IReadOnlyList<string> All =
        [Anonymous, Read, Cart, Checkout, Redeem, Reports];
}
