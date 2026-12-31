using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;
using Ticketing.Api.Middleware;

namespace Ticketing.Api.Configuration;

/// <summary>
/// Cross-origin access for the first-party interfaces (ADR 0029).
/// </summary>
/// <remarks>
/// <para>
/// The organization interface is a WebAssembly application served from its own origin, so every
/// call it makes to this API is cross-origin and the browser refuses it without these headers.
/// Nothing else needs them.
/// </para>
/// <para>
/// There is deliberately no <c>AllowAnyOrigin</c> path, not even in Development. An allowed
/// origin may read authenticated responses, and the difference between a permissive setting in
/// development and the same setting reaching production is one forgotten environment check.
/// Credentials are not allowed either: the token travels in the <c>Authorization</c> header,
/// which <c>AllowAnyHeader</c> covers, and no part of this system authenticates with a cookie
/// (spec section 5), so allowing credentials would widen the surface for nothing.
/// </para>
/// </remarks>
public static class CorsExtensions
{
    /// <summary>Name of the single policy, applied to every endpoint.</summary>
    public const string PolicyName = "FirstPartyInterfaces";

    /// <summary>Registers the cross-origin policy and validates the configured origins.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Application configuration.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddTicketingCors(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<BrowserClientOptions>()
            .Bind(configuration.GetSection(BrowserClientOptions.SectionName))
            .ValidateDataAnnotations()

            // A wildcard here would be silently accepted by AddPolicy and would then let any
            // site on the internet read an organization's data with the visitor's own token.
            // Failing at startup is the only reliable place to catch it.
            .Validate(
                options => Array.TrueForAll(options.AllowedOrigins, IsAnOrigin),
                "BrowserClients:AllowedOrigins must contain absolute origins such as "
                + "\"https://admin.example.com\", with no path, no trailing slash and no \"*\".")
            .ValidateOnStart();

        services.AddCors();

        // Configured from the container rather than from a lambda passed to AddCors, so the
        // origins come from the validated options object. Building a second service provider
        // here to read them would work and is what the obvious code does; it also duplicates
        // every singleton, which is why the analyzer forbids it.
        services.AddOptions<CorsOptions>()
            .Configure<IOptions<BrowserClientOptions>>((cors, clients) => cors.AddPolicy(
                PolicyName,
                policy => policy
                    .WithOrigins(clients.Value.AllowedOrigins)
                    .WithHeaders(
                        "Authorization",
                        "Content-Type",
                        "If-Match",
                        "Idempotency-Key",

                        // CorrelationIdMiddleware accepts an incoming one, so an interface can
                        // carry its own id through to the API's logs. Left out of this list, a
                        // preflight would refuse the whole request rather than that one header.
                        CorrelationIdMiddleware.HeaderName)
                    .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")

                    // Without this the clients cannot read either: ETag is required to send
                    // If-Match back on an admin update, and a browser exposes only the six
                    // simple response headers unless told otherwise.
                    .WithExposedHeaders("ETag", CorrelationIdMiddleware.HeaderName)));

        return services;
    }

    private static bool IsAnOrigin(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.PathAndQuery == "/"
        && !value.EndsWith('/')
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
