using System.Security.Claims;
using Ticketing.Application.Abstractions;

namespace Ticketing.Api.Authentication;

/// <summary>
/// Reads the tenant and channel from the authenticated principal's claims.
/// </summary>
/// <remarks>
/// Both values come from the token and never from a request body, route value or query
/// string, so a client cannot claim another organization's data or another channel's prices
/// and inventory (docs/design/phase1.md sections 5 and 8).
/// </remarks>
internal sealed class HttpContextTenantContext(IHttpContextAccessor httpContextAccessor)
    : ITenantContext
{
    /// <summary>Claim carrying the organization id.</summary>
    public const string OrganizationClaim = "org_id";

    /// <summary>Claim carrying the channel id.</summary>
    public const string ChannelClaim = "channel_id";

    /// <summary>Claim carrying the venue a gate device is stationed at.</summary>
    public const string VenueClaim = "venue_id";

    /// <inheritdoc />
    public Guid OrganizationId => ReadGuid(OrganizationClaim) ?? Guid.Empty;

    /// <inheritdoc />
    public Guid? ChannelId => ReadGuid(ChannelClaim);

    /// <inheritdoc />
    public Guid? VenueId => ReadGuid(VenueClaim);

    private Guid? ReadGuid(string claimType)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var value = principal.FindFirstValue(claimType);

        return Guid.TryParse(value, out var parsed) ? parsed : null;
    }
}
