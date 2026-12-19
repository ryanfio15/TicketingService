using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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
[Authorize]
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
}
