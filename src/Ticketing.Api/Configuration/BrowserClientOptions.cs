using System.ComponentModel.DataAnnotations;

namespace Ticketing.Api.Configuration;

/// <summary>
/// The browser origins allowed to call this API: the first-party organization and shopper
/// interfaces (ADR 0029). Every other caller is a server or a partner's own code, which is not
/// subject to the same-origin policy and needs nothing here.
/// </summary>
public sealed class BrowserClientOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "BrowserClients";

    /// <summary>
    /// Absolute origins, scheme and host and port, with no trailing slash. Empty means no
    /// browser client may call the API, which is the correct setting for a deployment that
    /// serves only partners.
    /// </summary>
    [Required]
    public string[] AllowedOrigins { get; init; } = [];
}
