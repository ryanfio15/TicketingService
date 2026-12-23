using System.ComponentModel.DataAnnotations;

namespace Ticketing.Infrastructure.Partners;

/// <summary>
/// How to reach the identity provider's administration API to mint partner clients
/// (spec section 12.6).
/// </summary>
/// <remarks>
/// Validated with <c>ValidateDataAnnotations().ValidateOnStart()</c> like every other options
/// class. Starting without these and discovering they are missing when an operator onboards a
/// partner is the failure mode M4 hit with the worker's connection string, which reported
/// "Application started" and then failed every pass.
/// </remarks>
public sealed class KeycloakOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Keycloak";

    /// <summary>
    /// Whether partner credentials are provisioned at a real provider. False selects the
    /// in-memory fake, which is what the test environment uses.
    /// </summary>
    /// <remarks>
    /// A switch rather than an absent section, so a deployment that means to use the fake says
    /// so. The alternative — treating missing configuration as "use the fake" — is how a
    /// production host ends up issuing credentials nobody can authenticate with.
    /// </remarks>
    public bool Enabled { get; set; }

    /// <summary>Base URL of the Keycloak server, e.g. <c>http://localhost:8180</c>.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>The realm partner clients are created in.</summary>
    public string Realm { get; set; } = "ticketing";

    /// <summary>
    /// Client id of the administrative client this service authenticates as, which must hold
    /// the realm-management roles <c>manage-clients</c> and <c>view-clients</c>.
    /// </summary>
    public string AdminClientId { get; set; } = string.Empty;

    /// <summary>
    /// The administrative client's secret. From user-secrets locally and the environment in
    /// CI and production; never from appsettings.
    /// </summary>
    public string AdminClientSecret { get; set; } = string.Empty;

    /// <summary>The audience partner tokens must carry, matching the API's expected audience.</summary>
    [Required]
    public string Audience { get; set; } = "ticketing-api";

    /// <summary>Scopes granted to a new partner client's service account.</summary>
    public IList<string> PartnerScopes { get; set; } =
        ["catalog:read", "orders:write", "reports:read"];
}
