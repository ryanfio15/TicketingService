using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.Idempotency;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Orders;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Refunds, voids and exchanges (spec section 11).
/// </summary>
/// <param name="refunds">Refund use cases.</param>
/// <param name="exchanges">Exchange use cases.</param>
/// <remarks>
/// Nothing here deletes. Every action is a state change on tickets that already exist, with an
/// audit row and an event (CLAUDE.md invariants 8 and 9).
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/orders")]
[DataOn(DataSource.RouteId, "id")]
[Authorize(Policy = Policies.AfterSale)]
[EnableRateLimiting(RateLimitPolicies.Checkout)]
public sealed class AfterSaleController(
    RefundService refunds,
    ExchangeService exchanges) : TicketingControllerBase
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
    /// <response code="400">The Idempotency-Key header is missing or too long.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller's role may not approve an amount this large.</response>
    /// <response code="404">No such order in the caller's organization.</response>
    /// <response code="409">
    /// Already redeemed or refunded, past the refund cutoff, more than the order's total, or
    /// <c>REFUND_IN_PROGRESS</c>: a refund of this order is saved and still being finished.
    /// </response>
    /// <response code="422">The request named no tickets, or tickets from another order.</response>
    [HttpPost("{id:guid}/refunds")]
    [Idempotent]
    [ProducesResponseType(typeof(RefundResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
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

    /// <summary>Moves admissions to another slot.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="request">Which tickets to give up, and what to move them to.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The exchange, applied or awaiting payment.</returns>
    /// <remarks>
    /// The target units are held before anything is priced or surrendered, so an exchange that
    /// cannot be satisfied answers <c>409</c> with the original tickets untouched (spec section
    /// 11 step 1). What happens next depends on the money:
    ///
    /// - nothing owed: applied immediately, answered <c>200</c>.
    /// - money owed *to* the buyer: the same, and the difference is refunded to the original payment.
    /// - the buyer owes the difference: answered <c>202</c> with a client secret, and applied
    ///   when the provider confirms. Until then the original admissions stay valid, because a
    ///   buyer who abandons a half-finished exchange must still be able to use what they bought.
    ///
    /// Tickets for events that are in different databases have to be exchanged one event at a time.
    ///
    /// Requires an <c>Idempotency-Key</c>, so a retry after a lost response returns the same
    /// exchange rather than holding a second set of units.
    /// </remarks>
    /// <response code="200">Applied. New admissions are issued.</response>
    /// <response code="202">Awaiting payment of the difference; use the client secret.</response>
    /// <response code="400">The Idempotency-Key header is missing or too long.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">
    /// The caller may not perform after-sale actions, or may not approve a refund this large.
    /// </response>
    /// <response code="404">No such order, slot or ticket type in the caller's organization.</response>
    /// <response code="409">
    /// Already redeemed, the target slot has no units left, or <c>EXCHANGE_IN_PROGRESS</c>: the exchange
    /// is saved and still being finished.
    /// </response>
    /// <response code="422">
    /// The request named no tickets, tickets from another order, or tickets for several events that are in
    /// different databases.
    /// </response>
    [HttpPost("{id:guid}/exchanges")]
    [Idempotent]
    [ProducesResponseType(typeof(ExchangeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ExchangeResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ExchangeResponse>> Exchange(
        Guid id,
        [FromBody] ExchangeRequest request,
        CancellationToken cancellationToken)
    {
        var result = await exchanges
            .StartAsync(id, request, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        // 202 while the buyer still owes money: the exchange is real and recorded, but the
        // admissions have not moved yet, and 200 would say they had.
        return result.Value.ClientSecret is null
            ? Ok(result.Value)
            : Accepted(result.Value);
    }
}
