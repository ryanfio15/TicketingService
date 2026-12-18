using Ticketing.Domain.Common;

namespace Ticketing.Domain.Organizations;

/// <summary>Lifecycle of an <see cref="Organization"/>.</summary>
public enum OrganizationStatus
{
    /// <summary>Trading normally.</summary>
    Active = 1,

    /// <summary>Suspended. Existing tickets stay valid; new sales are rejected.</summary>
    Suspended = 2,
}

/// <summary>
/// The tenant that owns every other row. Phase 1 runs a single organization, but every table
/// carries <c>OrganizationId</c> so multi-tenancy later needs no migration (CLAUDE.md).
/// </summary>
public sealed class Organization : AggregateRoot
{
    private Organization(Guid id, string name, OrganizationStatus status) : base(id)
    {
        Name = name;
        Status = status;
    }

    private Organization()
    {
    }

    /// <summary>Display name of the tenant.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>Current lifecycle state.</summary>
    public OrganizationStatus Status { get; private set; }

    /// <summary>Creates an active organization.</summary>
    /// <param name="name">Display name. Required, at most 200 characters.</param>
    /// <returns>The organization, or a validation error.</returns>
    public static Result<Organization> Create(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 200)
        {
            return Result<Organization>.Failure(OrganizationErrors.NameRequired);
        }

        return Result<Organization>.Success(
            new Organization(NewId(), trimmed, OrganizationStatus.Active));
    }

    /// <summary>
    /// Creates an active organization with a caller-supplied identity, for provisioning.
    /// </summary>
    /// <remarks>
    /// Provisioning is a control-plane operation and never reachable under a tenant token
    /// (ADR 0002). The id must be supplied rather than generated because the identity half of
    /// an organization lives in the OIDC provider: the realm pins <c>org_id</c> into every
    /// token, and a generated id would not match it, leaving every tenant-scoped query
    /// returning zero rows. All other invariants are the same as <see cref="Create"/>.
    /// </remarks>
    /// <param name="id">The identity the OIDC provider already issues. Must not be empty.</param>
    /// <param name="name">Display name. Required, at most 200 characters.</param>
    /// <returns>The organization, or a validation error.</returns>
    public static Result<Organization> Provision(Guid id, string? name)
    {
        if (id == Guid.Empty)
        {
            return Result<Organization>.Failure(OrganizationErrors.IdRequired);
        }

        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 200)
        {
            return Result<Organization>.Failure(OrganizationErrors.NameRequired);
        }

        return Result<Organization>.Success(
            new Organization(id, trimmed, OrganizationStatus.Active));
    }

    /// <summary>Suspends the organization. Idempotent.</summary>
    public void Suspend() => Status = OrganizationStatus.Suspended;

    /// <summary>Reactivates a suspended organization. Idempotent.</summary>
    public void Activate() => Status = OrganizationStatus.Active;
}

/// <summary>Error codes raised by <see cref="Organization"/>.</summary>
public static class OrganizationErrors
{
    /// <summary>The name was missing, blank, or too long.</summary>
    public static readonly Error NameRequired = new(
        "ORGANIZATION_NAME_REQUIRED",
        "Organization name is required and must be at most 200 characters.");

    /// <summary>Provisioning was asked for an empty identity.</summary>
    public static readonly Error IdRequired = new(
        "ORGANIZATION_ID_REQUIRED",
        "Provisioning an organization requires the identity issued by the OIDC provider.");
}
