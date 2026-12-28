using System.Security.Claims;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Abstractions;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Reports what the API has concluded about the caller from their token. This is the
/// authenticated endpoint M1 exits on, and it stays useful afterwards as the quickest way for
/// a partner to confirm their credentials, audience and scopes are configured correctly.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/whoami")]
[DataOn(DataSource.Control)]
[Authorize]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class WhoAmIController(ITenantContext tenantContext) : ControllerBase
{
    /// <summary>Describes the authenticated caller.</summary>
    /// <returns>The caller's subject, organization, channel, roles and scopes.</returns>
    /// <response code="200">The caller is authenticated.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    [HttpGet]
    [ProducesResponseType(typeof(WhoAmIResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult<WhoAmIResponse> Get()
    {
        // One claim name only. Reading both "roles" and ClaimTypes.Role used to make this
        // endpoint report roles that the authorization policies could not see, which is how
        // the role-claim mismatch stayed hidden until a real Keycloak token hit a policy.
        var roles = User.FindAll("roles")
            .Select(c => c.Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToArray();

        // Keycloak emits scopes as one space-delimited "scope" claim.
        var scopes = (User.FindFirstValue("scope") ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();

        return Ok(new WhoAmIResponse(
            Subject: User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"),
            ClientId: User.FindFirstValue("azp") ?? User.FindFirstValue("client_id"),
            OrganizationId: tenantContext.OrganizationId == Guid.Empty ? null : tenantContext.OrganizationId,
            ChannelId: tenantContext.ChannelId,
            Roles: roles,
            Scopes: scopes));
    }
}

/// <summary>What the API concluded about the caller from their token.</summary>
/// <param name="Subject">The user's subject identifier, for a staff token.</param>
/// <param name="ClientId">The OAuth client, for a machine token.</param>
/// <param name="OrganizationId">The tenant from the <c>org_id</c> claim, if present.</param>
/// <param name="ChannelId">The channel from the <c>channel_id</c> claim, for channel-scoped callers.</param>
/// <param name="Roles">Roles granted to the caller.</param>
/// <param name="Scopes">Scopes granted to the caller.</param>
public sealed record WhoAmIResponse(
    string? Subject,
    string? ClientId,
    Guid? OrganizationId,
    Guid? ChannelId,
    IReadOnlyCollection<string> Roles,
    IReadOnlyCollection<string> Scopes);
