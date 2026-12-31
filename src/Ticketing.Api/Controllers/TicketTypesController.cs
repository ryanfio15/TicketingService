using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Common;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Ticket type administration within a product: the admission categories and their base
/// prices (spec section 12).
/// </summary>
/// <param name="ticketTypes">Ticket type use cases.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/products/{productId:guid}/ticket-types")]
[DataOn(DataSource.RouteId, "productId")]
[Authorize(Policy = Policies.ProductManager)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class TicketTypesController(TicketTypeService ticketTypes) : TicketingControllerBase
{
    /// <summary>Adds a ticket type to a product.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="request">The ticket type to add.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created ticket type.</returns>
    /// <remarks>
    /// The base price may be omitted to add the category now and price it later, but a product
    /// cannot be published while any of its ticket types is unpriced.
    /// </remarks>
    /// <response code="201">The ticket type was created and is active.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    /// <response code="409">The product is archived, or the code is already used on it.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    [HttpPost]
    [ProducesResponseType(typeof(TicketTypeResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TicketTypeResponse>> Create(
        Guid productId,
        [FromBody] CreateTicketTypeRequest request,
        CancellationToken cancellationToken)
    {
        var result = await ticketTypes
            .CreateAsync(productId, request, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return CreatedAtAction(
            nameof(Get),
            new { version = RouteData.Values["version"], productId, id = result.Value.Id },
            result.Value);
    }

    /// <summary>Reads one ticket type.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ticket type.</returns>
    /// <response code="200">The ticket type. The ETag header carries its concurrency token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such ticket type on that product in the caller's organization.</response>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(TicketTypeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TicketTypeResponse>> Get(
        Guid productId,
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await ticketTypes
            .GetAsync(productId, id, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Lists a product's ticket types.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of ticket types.</returns>
    /// <response code="200">A page of ticket types, including inactive ones.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    /// <response code="422">The cursor was not one this API issued.</response>
    [HttpGet]
    [ProducesResponseType(typeof(Page<TicketTypeResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<Page<TicketTypeResponse>>> List(
        Guid productId,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await ticketTypes
            .ListAsync(productId, cursor, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Updates a ticket type's name, price and quantity limits.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated ticket type.</returns>
    /// <remarks>
    /// Requires <c>If-Match</c> carrying the ETag from a prior read. The code is not updatable.
    /// A new price applies to future sales only; existing orders keep the price frozen on their
    /// lines at checkout.
    /// </remarks>
    /// <response code="200">The ticket type was updated.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such ticket type on that product in the caller's organization.</response>
    /// <response code="409">The product is archived and its configuration cannot be changed.</response>
    /// <response code="412">The supplied ETag is stale. Re-read the ticket type and retry.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(TicketTypeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<TicketTypeResponse>> Update(
        Guid productId,
        Guid id,
        [FromBody] UpdateTicketTypeRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await ticketTypes
            .UpdateAsync(productId, id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Withdraws a ticket type from sale.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The deactivated ticket type.</returns>
    /// <remarks>
    /// Deactivating rather than deleting keeps historical order lines resolvable. A product
    /// whose every ticket type is inactive can no longer be published.
    /// </remarks>
    /// <response code="200">The ticket type is withdrawn from sale, or already was.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such ticket type on that product in the caller's organization.</response>
    /// <response code="409">The product is archived and its configuration cannot be changed.</response>
    [HttpPost("{id:guid}/deactivate")]
    [ProducesResponseType(typeof(TicketTypeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TicketTypeResponse>> Deactivate(
        Guid productId,
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await ticketTypes
            .DeactivateAsync(productId, id, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Returns a ticket type to sale.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The activated ticket type.</returns>
    /// <response code="200">The ticket type is on sale, or already was.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such ticket type on that product in the caller's organization.</response>
    /// <response code="409">The product is archived and its configuration cannot be changed.</response>
    [HttpPost("{id:guid}/activate")]
    [ProducesResponseType(typeof(TicketTypeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<TicketTypeResponse>> Activate(
        Guid productId,
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await ticketTypes
            .ActivateAsync(productId, id, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }
}
