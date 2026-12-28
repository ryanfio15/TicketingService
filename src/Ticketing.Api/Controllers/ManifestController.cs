using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Tickets;

namespace Ticketing.Api.Controllers;

/// <summary>
/// What a scanner downloads before working offline (spec section 10).
/// </summary>
/// <param name="manifests">Manifest use cases.</param>
/// <remarks>
/// Separate from <c>InventoryController</c>, which answers how many units a slot has left. A
/// manifest is a gate concern — it carries admission states and verification keys, and is read
/// by a device rather than an administrator.
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/slots")]
[DataOn(DataSource.RouteId, "id")]
[Authorize(Policy = Policies.RedeemTickets)]
[EnableRateLimiting(RateLimitPolicies.Redeem)]
public sealed class ManifestController(ManifestService manifests) : TicketingControllerBase
{
    /// <summary>Returns a slot's manifest, or the part of it that has changed.</summary>
    /// <param name="id">The slot being worked.</param>
    /// <param name="since">
    /// Only include tickets changed at or after this instant. Omit for the whole slot, which is
    /// what a device asks for once before doors; pass the previous response's <c>asOf</c> for the
    /// few-second deltas spec section 10 describes.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The manifest.</returns>
    /// <remarks>
    /// Scoped to the device's venue from its token, like redemption: a scanner stationed at one
    /// building has no business downloading another's admission list, and this list is enough to
    /// admit people with no network at all.
    ///
    /// Retired verification keys are included on purpose. They no longer sign, but a ticket
    /// issued before a rotation carries a payload only the old key verifies, and a device offline
    /// in a field cannot come back and ask for one.
    /// </remarks>
    /// <response code="200">The manifest, with verification keys and ticket states.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller may not redeem, or its token carries no venue.</response>
    /// <response code="404">No such slot, or it is not at this device's venue.</response>
    [HttpGet("{id:guid}/manifest")]
    [ProducesResponseType(typeof(SlotManifest), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SlotManifest>> Get(
        Guid id,
        [FromQuery] DateTimeOffset? since,
        CancellationToken cancellationToken)
    {
        var result = await manifests.GetAsync(id, since, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
