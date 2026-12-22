using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Ticketing.Api.Errors;
using Ticketing.Application.Abstractions;

namespace Ticketing.Api.RateLimiting;

/// <summary>
/// Wires the spec section 5 rate-limit policies onto the built-in ASP.NET Core limiter.
/// </summary>
public static class RateLimitingExtensions
{
    /// <summary>Registers the limiter and its policies.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Configuration, for the limits and tiers.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddTicketingRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddMemoryCache();
        services.AddScoped<RateLimitTierResolver>();

        services
            .AddOptions<RateLimitingOptions>()
            .Bind(configuration.GetSection(RateLimitingOptions.SectionName))
            .Validate(
                options => RateLimitPolicies.All.All(options.Policies.ContainsKey),
                "RateLimiting:Policies must define every policy named in RateLimitPolicies.")
            .Validate(
                options => options.Policies.Values.All(
                    policy => policy.PermitLimit > 0 && policy.WindowSeconds > 0),
                "Every rate-limit policy needs a positive permit limit and window.")
            .ValidateOnStart();

        services.AddRateLimiter(limiter =>
        {
            // 429, not the framework's default 503. A client reading 503 retries as though the
            // service were down; 429 with Retry-After says what happened and when to return.
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            foreach (var policy in RateLimitPolicies.All)
            {
                AddPolicy(limiter, policy);
            }

            limiter.OnRejected = async (context, cancellationToken) =>
            {
                // The limiter runs before MVC, so nothing else would produce a problem document
                // and the client would get a bare 429 against the error contract.
                var problem = ProblemDetailsBuilder.Build(
                    StatusCodes.Status429TooManyRequests,
                    "Too many requests",
                    "Too many requests. Retry after the interval in the Retry-After header.",
                    "RATE_LIMIT_EXCEEDED",
                    context.HttpContext);

                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.ContentType = "application/problem+json";

                await context.HttpContext.Response.WriteAsJsonAsync(
                    problem,
                    options: null,
                    contentType: "application/problem+json",
                    cancellationToken).ConfigureAwait(false);
            };
        });

        return services;
    }

    private static void AddPolicy(RateLimiterOptions limiter, string policyName) =>
        limiter.AddPolicy(policyName, httpContext =>
        {
            var services = httpContext.RequestServices;
            var options = services.GetRequiredService<IOptions<RateLimitingOptions>>().Value;

            if (!options.Enabled)
            {
                return RateLimitPartition.GetNoLimiter("disabled");
            }

            var tenant = services.GetRequiredService<ITenantContext>();

            // Parked by RateLimitTierMiddleware, which awaited the lookup properly. Reading it
            // here keeps partition selection free of I/O.
            var tier = httpContext.Items.TryGetValue(
                RateLimitTierMiddleware.TierItemKey, out var parked)
                ? parked as string
                : null;

            var settings = options.Resolve(policyName, tier);
            if (settings is null)
            {
                return RateLimitPartition.GetNoLimiter("unconfigured");
            }

            // Singletons, deliberately: the limiter the factory builds is cached by the framework
            // and outlives the request, so capturing anything scoped here would be a captive
            // dependency that stops working after the first request's scope is disposed.
            var store = services.GetRequiredService<IRateLimitStore>();
            var accessor = services.GetRequiredService<IHttpContextAccessor>();

            return RateLimitPartition.Get(
                Partition(httpContext, policyName, tenant),
                key => new StoreBackedRateLimiter(store, accessor, key, settings));
        });

    /// <summary>
    /// Composes the key a request's window is counted against (spec section 5).
    /// </summary>
    /// <remarks>
    /// By <c>client_id</c> for a machine caller, by subject for a person, and by IP only when
    /// there is no token at all. The identity never comes from anything a caller sets freely: a
    /// header-derived partition would let one client exhaust another's allowance by claiming to
    /// be them, or dodge its own by claiming to be somebody new.
    ///
    /// <c>X-Forwarded-For</c> is deliberately not consulted. Behind the reverse proxy spec
    /// section 5 assumes, that header is trustworthy only once the proxy sets it and the app is
    /// configured to trust it; reading it unconditionally would let any anonymous caller choose
    /// their own partition and defeat the anonymous limit outright. Until <c>ForwardedHeaders</c>
    /// is configured for the chosen host, the connection address is the honest answer — recorded
    /// as a limitation in docs/progress.md.
    /// </remarks>
    private static string Partition(
        HttpContext httpContext,
        string policyName,
        ITenantContext tenant)
    {
        var user = httpContext.User;

        var identity = user.Identity?.IsAuthenticated == true
            ? user.FindFirstValue("azp")
                ?? user.FindFirstValue("client_id")
                ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? user.FindFirstValue("sub")
                ?? "authenticated-without-identity"
            : $"ip:{httpContext.Connection.RemoteIpAddress}";

        // The redeem policy is per device, which is what its burst allowance is sized for: one
        // gate's rush must not spend the allowance of every other gate in the venue.
        return string.Equals(policyName, RateLimitPolicies.Redeem, StringComparison.Ordinal)
            && tenant.VenueId is { } venueId
            ? $"{policyName}:{tenant.OrganizationId}:{venueId}:{identity}"
            : $"{policyName}:{tenant.OrganizationId}:{identity}";
    }

    /// <summary>Writes the <c>RateLimit-*</c> headers spec section 5 requires.</summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="decision">The limiter's answer.</param>
    /// <remarks>
    /// Called by <see cref="StoreBackedRateLimiter"/> on every decision, allowed or not, because
    /// the spec puts these headers on <em>every</em> response and the framework surfaces a lease
    /// only on rejection.
    /// </remarks>
    internal static void WriteHeaders(HttpContext httpContext, RateLimitDecision decision)
    {
        if (httpContext.Response.HasStarted)
        {
            return;
        }

        var headers = httpContext.Response.Headers;

        headers["RateLimit-Limit"] = decision.Limit.ToString(CultureInfo.InvariantCulture);
        headers["RateLimit-Remaining"] = decision.Remaining.ToString(CultureInfo.InvariantCulture);

        var seconds = Math.Max(0, (int)Math.Ceiling(decision.RetryAfter.TotalSeconds));
        headers["RateLimit-Reset"] = seconds.ToString(CultureInfo.InvariantCulture);

        if (!decision.Allowed)
        {
            headers.RetryAfter = Math.Max(1, seconds).ToString(CultureInfo.InvariantCulture);
        }
    }
}
