using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Common;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Venue administration: where slots happen (spec section 12).
/// </summary>
/// <param name="venues">Venue use cases.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/venues")]
[DataOn(DataSource.Control)]
[Authorize(Policy = Policies.ProductManager)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class VenuesController(VenueService venues) : TicketingControllerBase
{
    /// <summary>Creates a venue.</summary>
    /// <param name="request">The venue to create.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created venue.</returns>
    /// <response code="201">The venue was created. The ETag header carries its concurrency token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="409">Another venue in the organization already uses that name.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    [HttpPost]
    [ProducesResponseType(typeof(VenueResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<VenueResponse>> Create(
        [FromBody] CreateVenueRequest request,
        CancellationToken cancellationToken)
    {
        var result = await venues.CreateAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        // The version segment is echoed from the route so the Location header stays on the
        // version the caller actually used.
        return CreatedAtAction(
            nameof(Get),
            new { version = RouteData.Values["version"], id = result.Value.Id },
            result.Value);
    }

    /// <summary>Reads one venue.</summary>
    /// <param name="id">The venue id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The venue.</returns>
    /// <response code="200">The venue. The ETag header carries its concurrency token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such venue in the caller's organization.</response>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(VenueResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<VenueResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var result = await venues.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Lists venues, newest page first.</summary>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of venues.</returns>
    /// <response code="200">A page of venues, with a cursor for the next page when one exists.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="422">The cursor was not one this API issued.</response>
    [HttpGet]
    [ProducesResponseType(typeof(Page<VenueResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<Page<VenueResponse>>> List(
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await venues.ListAsync(cursor, limit, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Updates a venue's name and capacity.</summary>
    /// <param name="id">The venue id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated venue.</returns>
    /// <remarks>
    /// Requires <c>If-Match</c> carrying the ETag from a prior read, so two admins editing the
    /// same venue cannot silently overwrite each other.
    /// </remarks>
    /// <response code="200">The venue was updated. The ETag header carries the new token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such venue in the caller's organization.</response>
    /// <response code="409">Another venue in the organization already uses that name.</response>
    /// <response code="412">The supplied ETag is stale. Re-read the venue and retry.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(VenueResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<VenueResponse>> Update(
        Guid id,
        [FromBody] UpdateVenueRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await venues
            .UpdateAsync(id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }
}
