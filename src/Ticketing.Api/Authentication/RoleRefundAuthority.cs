using System.Security.Claims;
using Ticketing.Application.Orders;

namespace Ticketing.Api.Authentication;

/// <summary>
/// What the caller's role may approve (spec section 11).
/// </summary>
/// <param name="httpContextAccessor">The current principal.</param>
/// <remarks>
/// Spec section 11: "Support can override within their amount limit; Finance has no limit."
/// Implemented in the API layer because it reads roles, and read from the token rather than a
/// request field for the same reason every other scoping decision is.
/// </remarks>
internal sealed class RoleRefundAuthority(IHttpContextAccessor httpContextAccessor)
    : IRefundAuthority
{
    /// <summary>Most a Support role may approve, in the order's currency.</summary>
    /// <remarks>
    /// A constant until the spec says where it should be configured. A per-organization limit is
    /// the obvious shape, and nothing here prevents it: the whole rule lives behind
    /// <see cref="IRefundAuthority"/>, so it moves without touching the refund use case.
    /// </remarks>
    public const decimal SupportLimit = 500m;

    /// <inheritdoc />
    public bool MayApprove(decimal amount)
    {
        var user = httpContextAccessor.HttpContext?.User;

        if (user?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        // Finance and OrgAdmin have no ceiling. Finance because the spec says so; OrgAdmin
        // because an administrator who cannot approve a refund their own staff can is a role
        // hierarchy nobody would describe that way.
        if (user.IsInRole(Roles.Finance) || user.IsInRole(Roles.OrgAdmin))
        {
            return true;
        }

        return (user.IsInRole(Roles.Support) || user.IsInRole(Roles.BoxOffice))
            && amount <= SupportLimit;
    }
}
