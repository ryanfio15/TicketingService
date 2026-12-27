using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace Ticketing.Api.Configuration;

/// <summary>Reads the caller's address and scheme from a trusted reverse proxy.</summary>
public static class TrustedProxyExtensions
{
    /// <summary>Registers the trusted proxies.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Configuration, for the proxies.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddTrustedProxies(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services
            .AddOptions<TrustedProxyOptions>()
            .Bind(configuration.GetSection(TrustedProxyOptions.SectionName))
            .Validate(
                options => options.IsValid,
                "TrustedProxies needs IP addresses, CIDR networks and between 1 and 10 hops.")
            .ValidateOnStart();

        services
            .AddOptions<ForwardedHeadersOptions>()
            .Configure<IOptions<TrustedProxyOptions>>((forwarded, trusted) =>
            {
                // The framework trusts loopback by default, and trusts everybody when both lists
                // are empty, so the headers are switched off entirely unless a proxy is named.
                forwarded.KnownProxies.Clear();
                forwarded.KnownIPNetworks.Clear();
                forwarded.ForwardedHeaders = ForwardedHeaders.None;

                if (!trusted.Value.Any)
                {
                    return;
                }

                forwarded.ForwardedHeaders =
                    ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                forwarded.ForwardLimit = trusted.Value.Hops;

                foreach (var address in trusted.Value.Addresses)
                {
                    forwarded.KnownProxies.Add(IPAddress.Parse(address));
                }

                foreach (var network in trusted.Value.Networks)
                {
                    forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
                }
            });

        return services;
    }
}
