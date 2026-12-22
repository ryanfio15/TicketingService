using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ticketing.Api.Authentication;
using Ticketing.Application.Orders;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Refunds, voids and exchanges (spec section 11).
/// </summary>
/// <param name="refunds">Refund use cases.</param>
/// <remarks>
/// Nothing here deletes. Every action is a state change on tickets that already exist, with an
/// audit row and an event (CLAUDE.md invariants 8 and 9).
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/orders")]
[Authorize(Policy = Policies.AfterSale)]
public sealed class AfterSaleController(RefundService refunds) : TicketingControllerBase
{
    /// <summary>Refunds named tickets on an order.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="request">Which tickets, and why.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The refund.</returns>
    /// <remarks>
    /// The amount comes from each line's frozen breakdown, never from current prices (invariant
    /// 4), minus the product's refund fee. Requires an <c>Idempotency-Key</c>: a retried refund
    /// must not return the money twice, and the refund's own id is what the provider is keyed on.
    ///
    /// The tickets are invalidated and the refund recorded before the provider is called, so a
    /// crash between the two leaves a refund to retry rather than a valid admission for money
    /// already returned.
    /// </remarks>
    /// <response code="201">The refund was recorded; its status says whether money has moved.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller's role may not approve an amount this large.</response>
    /// <response code="404">No such order in the caller's organization.</response>
    /// <response code="409">Already redeemed, past the refund cutoff, or more than the order's total.</response>
    /// <response code="422">The request named no tickets, or tickets from another order.</response>
    [HttpPost("{id:guid}/refunds")]
    [ProducesResponseType(typeof(RefundResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RefundResponse>> Refund(
        Guid id,
        [FromBody] RefundRequest request,
        CancellationToken cancellationToken)
    {
        var result = await refunds
            .RefundAsync(id, request, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        return CreatedAtAction(
            nameof(Refund),
            new { id, version = "1.0" },
            result.Value);
    }
}
