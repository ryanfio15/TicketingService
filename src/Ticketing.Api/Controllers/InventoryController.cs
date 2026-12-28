using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Inventory;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Inventory reads and capacity administration for a slot (spec sections 6 and 12).
/// </summary>
/// <param name="inventory">Inventory use cases.</param>
/// <remarks>
/// There is deliberately no endpoint here for placing a hold. Spec section 4 places that on
/// <c>POST /carts/{id}/items</c>, because a hold exists to protect a specific buyer's basket and
/// has no meaning without one. Adding a standalone hold endpoint now would publish API surface
/// that carts supersede in M4, so hold placement stays behind the application service until the
/// cart that owns it exists.
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}")]
[DataOn(DataSource.RouteId, "slotId")]
[Authorize]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class InventoryController(InventoryService inventory) : TicketingControllerBase
{
    /// <summary>Reads how many units of a slot remain.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The slot's capacity, held, sold and available counts.</returns>
    /// <remarks>
    /// **The returned counts are advisory.** The hold statement is the only authority on whether
    /// units are available, so a client may be refused with `409 INVENTORY_INSUFFICIENT` even
    /// immediately after this reported units remaining, and must handle that (spec section 6).
    /// </remarks>
    /// <response code="200">The slot's current counts.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such slot in the caller's organization, or it has no pool.</response>
    [HttpGet("slots/{slotId:guid}/availability")]
    [ProducesResponseType(typeof(AvailabilityResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AvailabilityResponse>> GetAvailability(
        Guid slotId,
        CancellationToken cancellationToken)
    {
        var result = await inventory
            .GetAvailabilityAsync(slotId, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Changes how many units of a slot exist.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="request">The new capacity.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The slot's counts after the change.</returns>
    /// <remarks>
    /// Raising capacity always succeeds. Lowering it is refused with
    /// `409 INVENTORY_CAPACITY_BELOW_COMMITTED` when units are already held or sold, rather than
    /// cancelling somebody's confirmed sale to satisfy the request. Read the availability
    /// endpoint to see how many units are committed.
    ///
    /// A capacity change is a sensitive action and writes an audit row in the same transaction
    /// (spec section 6, CLAUDE.md invariant 9).
    /// </remarks>
    /// <response code="200">The new counts.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager role.</response>
    /// <response code="404">No such slot in the caller's organization, or it has no pool.</response>
    /// <response code="409">The new capacity is below the units already held or sold.</response>
    /// <response code="422">The capacity was negative.</response>
    [HttpPut("slots/{slotId:guid}/capacity")]
    [Authorize(Policy = Policies.ProductManager)]
    [ProducesResponseType(typeof(AvailabilityResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<AvailabilityResponse>> SetCapacity(
        Guid slotId,
        [FromBody] SetCapacityRequest request,
        CancellationToken cancellationToken)
    {
        var result = await inventory
            .SetCapacityAsync(slotId, request, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Reserves some of a slot's units for one channel.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="request">The channel, size, fallback rule and release time.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The allotment as it now stands.</returns>
    /// <remarks>
    /// Allotted units are carved out of the slot's shared pool, so reserving units for a partner
    /// never changes the slot's total capacity. Setting `units` to 0 gives the units back.
    ///
    /// `allowsSharedFallback` decides what the allotment means commercially: false is a hard cap
    /// on what the channel may sell, true is a guaranteed minimum it may exceed by drawing on the
    /// shared pool.
    ///
    /// **The channel id is not yet validated.** Channels arrive in M6, so this may name a channel
    /// that does not exist. Nothing issues tokens carrying a `channel_id` until then, so no caller
    /// can reach such an allotment (spec section 6).
    /// </remarks>
    /// <response code="200">The allotment.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager role.</response>
    /// <response code="404">No such slot in the caller's organization, or it has no pool.</response>
    /// <response code="409">
    /// The shared pool has too few uncommitted units, or the channel has already committed more
    /// than the requested size.
    /// </response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    [HttpPut("slots/{slotId:guid}/allotments")]
    [Authorize(Policy = Policies.ProductManager)]
    [ProducesResponseType(typeof(AllotmentResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<AllotmentResponse>> SetAllotment(
        Guid slotId,
        [FromBody] SetAllotmentRequest request,
        CancellationToken cancellationToken)
    {
        var result = await inventory
            .SetAllotmentAsync(slotId, request, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
