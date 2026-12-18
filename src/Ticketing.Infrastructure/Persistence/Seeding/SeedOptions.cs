using System.ComponentModel.DataAnnotations;

namespace Ticketing.Infrastructure.Persistence.Seeding;

/// <summary>
/// The single organization provisioned out of band in Phase 1 (ADR 0002).
/// </summary>
/// <remarks>
/// <para>
/// The identity is configuration rather than a compiled-in constant because it must equal the
/// <c>org_id</c> the OIDC provider puts in every token, and that value differs per environment:
/// the development realm at <c>docker/keycloak/ticketing-realm.json</c> pins one value, and a
/// staging or production realm will pin another. A mismatch is silent — every tenant-scoped
/// query simply returns zero rows — so the two halves are kept in step here, in one documented
/// place, and verified by the seeder writing an audit row.
/// </para>
/// </remarks>
public sealed class SeedOptions
{
    /// <summary>Configuration section these options bind to.</summary>
    public const string SectionName = "Seed";

    /// <summary>
    /// Identity of the organization to provision. Must equal the <c>org_id</c> claim the OIDC
    /// provider issues, or nothing the tokens can reach will exist.
    /// </summary>
    [Required]
    public Guid OrganizationId { get; init; }

    /// <summary>Display name for the provisioned organization.</summary>
    [Required]
    [StringLength(200, MinimumLength = 1)]
    public string OrganizationName { get; init; } = string.Empty;
}
