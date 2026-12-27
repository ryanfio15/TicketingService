using System.Net;

namespace Ticketing.Api.Configuration;

/// <summary>Which reverse proxies may say where a request really came from.</summary>
/// <remarks>
/// With none configured, forwarding headers are ignored. That is the safe default: anybody can
/// send <c>X-Forwarded-For</c>, so believing it from an unknown address would let a caller pick
/// their own rate-limit window.
/// </remarks>
public sealed class TrustedProxyOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "TrustedProxies";

    /// <summary>Addresses of individual proxies, e.g. <c>10.0.0.4</c>.</summary>
    public IList<string> Addresses { get; } = [];

    /// <summary>Networks the proxies are in, in CIDR form, e.g. <c>10.0.0.0/24</c>.</summary>
    public IList<string> Networks { get; } = [];

    /// <summary>
    /// How many proxies a request passes through. Two when a CDN sits in front of the ingress.
    /// </summary>
    public int Hops { get; set; } = 1;

    /// <summary>Whether any proxy is trusted.</summary>
    public bool Any => Addresses.Count > 0 || Networks.Count > 0;

    /// <summary>Whether every entry can be read.</summary>
    public bool IsValid =>
        Hops is >= 1 and <= 10
        && Addresses.All(address => IPAddress.TryParse(address, out _))
        && Networks.All(network => IPNetwork.TryParse(network, out _));
}
