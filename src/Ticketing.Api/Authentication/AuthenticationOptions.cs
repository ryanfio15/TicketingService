using System.ComponentModel.DataAnnotations;

namespace Ticketing.Api.Authentication;

/// <summary>
/// JWT bearer settings. Validated at startup so a misconfigured authority fails the
/// deployment rather than every request.
/// </summary>
public sealed class TicketingAuthenticationOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "Authentication";

    /// <summary>
    /// The OpenID Connect authority, e.g. <c>http://localhost:8180/realms/ticketing</c>.
    /// Its published JWKS is what signatures are checked against.
    /// </summary>
    [Required]
    public string Authority { get; set; } = string.Empty;

    /// <summary>The audience every token must carry.</summary>
    [Required]
    public string Audience { get; set; } = string.Empty;

    /// <summary>
    /// Whether metadata must be fetched over HTTPS. False only for local Keycloak over
    /// plain HTTP; a startup check refuses to let it be false outside development.
    /// </summary>
    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>
    /// Symmetric signing key used instead of the authority, for the Testing environment only.
    /// Tests mint their own tokens with the roles and scopes a case needs, rather than
    /// disabling authorization (CLAUDE.md).
    /// </summary>
    public string? TestSigningKey { get; set; }
}
