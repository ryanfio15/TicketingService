using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Idempotency;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Orders;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Shopping carts and the holds they own (spec sections 4 and 9).
/// </summary>
/// <param name="carts">Cart use cases.</param>
/// <param name="checkout">The checkout saga.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/carts")]
[DataOn(DataSource.RouteId, "id")]
[Authorize]
[EnableRateLimiting(RateLimitPolicies.Cart)]
public sealed class CartsController(
    CartService carts,
    CheckoutService checkout) : TicketingControllerBase
{
    /// <summary>Opens a cart.</summary>
    /// <param name="request">The optional buyer reference.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The empty cart.</returns>
    /// <remarks>
    /// Requires an `Idempotency-Key`. A retry after a lost response returns the same cart rather
    /// than opening a second one the buyer will never see.
    ///
    /// The cart is bound to the caller's channel, taken from the token and never from the body.
    /// </remarks>
    /// <response code="201">The cart was opened.</response>
    /// <response code="400">The Idempotency-Key header is missing or too long.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="409">A request with this idempotency key is still running.</response>
    /// <response code="422">The key was reused with a different body.</response>
    [HttpPost]
    [DataOn(DataSource.BodyId, "slotId")]
    [Idempotent]
    [ProducesResponseType(typeof(CartResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CartResponse>> Create(
        [FromBody] CreateCartRequest request,
        CancellationToken cancellationToken)
    {
        var result = await carts.CreateAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return CreatedAtAction(
            nameof(Get),
            new { version = RouteData.Values["version"], id = result.Value.Id },
            result.Value);
    }

    /// <summary>Reads a cart.</summary>
    /// <param name="id">The cart id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The cart and its lines.</returns>
    /// <remarks>
    /// Every amount is a quote, not a promise: checkout prices the basket again and refuses with
    /// `409 PRICE_CHANGED` if the total has moved.
    /// </remarks>
    /// <response code="200">The cart.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such cart in the caller's organization.</response>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(CartResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CartResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var result = await carts.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Adds a line, placing a hold on the units.</summary>
    /// <param name="id">The cart id.</param>
    /// <param name="request">The slot, ticket type and quantity.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated cart.</returns>
    /// <remarks>
    /// **This is where inventory is taken.** The hold lasts as long as the product configures,
    /// ten minutes by default, and checkout extends it once to cover payment.
    ///
    /// A `409 INVENTORY_INSUFFICIENT` is the ordinary answer under contention, not an error
    /// condition: the availability endpoint is advisory, and the hold statement is the authority.
    /// Clients must handle it even when availability said units remained.
    ///
    /// Requires an `Idempotency-Key`, so a retry after a lost response does not place a second
    /// hold the buyer never asked for.
    /// </remarks>
    /// <response code="200">The line was added.</response>
    /// <response code="400">The Idempotency-Key header is missing or too long.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such cart, slot or ticket type.</response>
    /// <response code="409">Not enough inventory, the slot is not on sale, or the cart is closed.</response>
    /// <response code="422">The quantity broke the ticket type's per-order limits.</response>
    [HttpPost("{id:guid}/items")]
    [Idempotent]
    [ProducesResponseType(typeof(CartResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CartResponse>> AddItem(
        Guid id,
        [FromBody] AddCartItemRequest request,
        CancellationToken cancellationToken)
    {
        var result = await carts.AddItemAsync(id, request, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Removes a line, releasing its hold.</summary>
    /// <param name="id">The cart id.</param>
    /// <param name="itemId">The line to remove.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated cart.</returns>
    /// <response code="200">The line was removed and its units returned.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such cart, or no such line in it.</response>
    /// <response code="409">The cart is no longer open.</response>
    [HttpDelete("{id:guid}/items/{itemId:guid}")]
    [ProducesResponseType(typeof(CartResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CartResponse>> RemoveItem(
        Guid id,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var result = await carts
            .RemoveItemAsync(id, itemId, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Turns the cart into an order and starts its payment.</summary>
    /// <param name="id">The cart id.</param>
    /// <param name="request">
    /// Which payment surface to use. Optional: omit it for a client secret.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The order, and either the provider's client secret or a URL to redirect to.</returns>
    /// <remarks>
    /// **Answers `202 Accepted`, because the purchase is not finished.** The buyer still has to
    /// pay, and confirmation arrives by webhook. Poll `GET /orders/{id}` or listen for
    /// `order.confirmed`.
    ///
    /// **Two payment surfaces, and the card never touches this API either way** (invariant 6).
    /// Send no body and the answer carries `clientSecret`, which the client hands to the provider's
    /// fields embedded in its own page. Send `successUrl` and `cancelUrl` and the answer carries
    /// `redirectUrl` instead: the provider hosts the page, so no card field exists on the caller's
    /// origin at all (ADR 0032). Both URLs are required together, and each is refused with
    /// `422 PAYMENT_RETURN_URL_NOT_ALLOWED` unless its origin is configured for this deployment.
    ///
    /// Checkout prices the basket again. If a rule expired since the items were added, it returns
    /// `409 PRICE_CHANGED` rather than silently charging the new total.
    ///
    /// A zero-total order skips the provider entirely and comes back already `Confirmed`, with
    /// neither token.
    ///
    /// Requires an `Idempotency-Key`. A retry returns the same order and the same intent, never a
    /// second charge.
    /// </remarks>
    /// <response code="202">The order was created and payment has started.</response>
    /// <response code="400">The Idempotency-Key header is missing or too long.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such cart in the caller's organization.</response>
    /// <response code="409">
    /// The price moved, a hold lapsed, the cart is empty or closed, or the provider was
    /// unreachable.
    /// </response>
    /// <response code="422">A return URL's origin is not configured for this deployment.</response>
    // Checkout is the expensive, money-moving step and gets its own, much tighter policy
    // (spec section 5): 30/min rather than the 120/min a cart's own operations allow.
    [EnableRateLimiting(RateLimitPolicies.Checkout)]
    [HttpPost("{id:guid}/checkout")]
    [Idempotent]
    [ProducesResponseType(typeof(CheckoutResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CheckoutResponse>> Checkout(
        Guid id,
        [FromBody] CheckoutRequest? request,
        CancellationToken cancellationToken)
    {
        var result = await checkout
            .CheckoutAsync(id, request, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure
            ? Problem(result.Error)
            : Accepted(result.Value);
    }
}
