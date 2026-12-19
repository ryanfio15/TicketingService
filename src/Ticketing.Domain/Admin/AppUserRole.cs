using Ticketing.Domain.Common;

namespace Ticketing.Domain.Admin;

/// <summary>
/// One role granted to a user, as a validated name.
/// </summary>
/// <remarks>
/// The canonical list lives here, in the domain, rather than in the API's authorization
/// constants, because the "last administrator" rule is a domain rule that has to know which name
/// means administrator. <c>Ticketing.Api.Authentication.Roles</c> carries the same names for
/// policy wiring, and a test asserts the two agree so they cannot drift.
/// </remarks>
/// <remarks>
/// A record class rather than a record struct so it can be mapped as an owned collection, which
/// EF Core requires to be a reference type. Equality stays structural, which is what the role
/// set comparisons rely on.
/// </remarks>
public sealed record AppUserRole
{
    /// <summary>Everything in the organization, including users and partners.</summary>
    public const string OrgAdminName = "OrgAdmin";

    /// <summary>Venues, products, slots, ticket types, prices, capacity.</summary>
    public const string ProductManagerName = "ProductManager";

    /// <summary>Sell, look up orders, reissue tickets.</summary>
    public const string BoxOfficeName = "BoxOffice";

    /// <summary>Look up orders; refunds, voids and exchanges up to a configured amount.</summary>
    public const string SupportName = "Support";

    /// <summary>Reports, reconciliation, refunds of any amount.</summary>
    public const string FinanceName = "Finance";

    /// <summary>Redeem tickets and read manifests at assigned venues.</summary>
    public const string GateStaffName = "GateStaff";

    private static readonly string[] Known =
    [
        OrgAdminName,
        ProductManagerName,
        BoxOfficeName,
        SupportName,
        FinanceName,
        GateStaffName,
    ];

    private AppUserRole(string name) => Name = name;

    /// <summary>Required by EF Core for materialisation. Not for application code.</summary>
    private AppUserRole()
    {
    }

    /// <summary>The role name, exactly as the system defines it.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>Every role this system defines (spec section 5).</summary>
    public static IReadOnlyList<string> KnownNames => Known;

    /// <summary>The organization administrator role.</summary>
    public static AppUserRole OrgAdmin => new(OrgAdminName);

    /// <summary>
    /// Parses a role name.
    /// </summary>
    /// <param name="name">The candidate name. Matched case-insensitively.</param>
    /// <returns>
    /// The role, or <see cref="AppUserErrors.RoleUnknown"/>. Unknown names are refused rather
    /// than ignored: silently dropping one would grant a user less than the operator approved
    /// while reporting success.
    /// </returns>
    public static Result<AppUserRole> FromName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return Result<AppUserRole>.Failure(AppUserErrors.RoleUnknown);
        }

        foreach (var known in Known)
        {
            if (string.Equals(known, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                // Stored in the system's own casing, so comparisons elsewhere can be ordinal.
                return Result<AppUserRole>.Success(new AppUserRole(known));
            }
        }

        return Result<AppUserRole>.Failure(AppUserErrors.RoleUnknown);
    }

    /// <inheritdoc />
    public override string ToString() => Name;
}
