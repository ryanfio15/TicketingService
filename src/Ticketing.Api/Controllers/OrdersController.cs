using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Common;
using Ticketing.Application.Orders;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Orders;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Reading orders (spec sections 4 and 9).
/// </summary>
/// <param name="orders">Order use cases.</param>
/// <param name="tickets"></param>
/// <remarks>
/// There is no endpoint here that changes an order. Checkout creates one, the provider's webhook
/// confirms it, and the after-sale endpoints in M5 refund, void and exchange. An order is never
/// hard-deleted (CLAUDE.md invariant 8).
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/orders")]
[DataOn(DataSource.RouteId, "id")]
[Authorize]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class OrdersController(OrderService orders, TicketService tickets) : TicketingControllerBase
{
    /// <summary>Reads one order.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The order, its frozen lines and its payment.</returns>
    /// <remarks>
    /// How a client learns whether a purchase succeeded when it is not listening for the
    /// `order.confirmed` webhook. The breakdown on each line is the one frozen at checkout, read
    /// back rather than recomputed, so it still reflects the rules in force when the buyer paid.
    /// </remarks>
    /// <response code="200">The order.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such order in the caller's organization.</response>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(OrderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OrderResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var result = await orders.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Lists an order's issued tickets.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The order's tickets, including their admission codes.</returns>
    /// <remarks>
    /// How a buyer collects what they bought (spec section 10). An order that exists but has not
    /// been paid for yet answers with an empty list rather than a 404, so a client polling after
    /// checkout sees "not yet" instead of "no such order".
    /// </remarks>
    /// <response code="200">The order's tickets, possibly none.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such order in the caller's organization.</response>
    [HttpGet("{id:guid}/tickets")]
    [ProducesResponseType(typeof(IReadOnlyList<TicketResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<TicketResponse>>> GetTickets(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await tickets.ListForOrderAsync(id, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Lists the organization's orders, newest first.</summary>
    /// <param name="status">Filter by status, or omit for all.</param>
    /// <param name="from">Earliest creation time to include, or omit for no lower bound.</param>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of orders.</returns>
    /// <remarks>
    /// Where orders are spread over several databases, the list can be a few seconds behind. Reading one
    /// order by its id is always current. An <c>eTag</c> in the list then differs from the order's own.
    /// </remarks>
    /// <response code="200">A page of orders.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="422">The cursor was not one this API issued.</response>
    /// <response code="503">The list is being prepared after an installation change. Try again later.</response>
    [HttpGet]
    [DataOn(DataSource.Reporting)]
    [ProducesResponseType(typeof(Page<OrderResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<Page<OrderResponse>>> List(
        [FromQuery] OrderStatus? status,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await orders
            .ListAsync(status, from, cursor, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
