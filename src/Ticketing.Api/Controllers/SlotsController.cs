using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Common;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Slot administration: a product's dated occurrences, created in bulk from a recurrence rule
/// (spec section 12.4).
/// </summary>
/// <param name="slots">Slot use cases.</param>
/// <param name="cancellations">Slot cancellation use cases.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}")]
[DataOn(DataSource.RouteId, "id")]
[Authorize(Policy = Policies.ProductManager)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class SlotsController(SlotService slots, SlotCancellationService cancellations)
    : TicketingControllerBase
{
    /// <summary>Creates a product's slots in bulk from a recurrence rule.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="request">The recurrence rule.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many slots were created, and the range they span.</returns>
    /// <remarks>
    /// Times are read in the venue's time zone and stored as UTC, so a run crossing a daylight
    /// saving boundary keeps its local start time. A local time the clocks skipped is omitted;
    /// one that happens twice resolves to the first instant.
    ///
    /// All or nothing: if any generated start already has a slot the whole batch is refused, so
    /// re-running a rule cannot silently double a run. At most 2,000 slots per request; spec
    /// section 12.4 moves larger batches to a worker job, which arrives in M4.
    /// </remarks>
    /// <response code="201">The slots were created.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    /// <response code="409">The product is archived, or a slot already starts at one of these times.</response>
    /// <response code="422">The rule was well formed but unusable, or would exceed the batch ceiling.</response>
    [HttpPost("products/{productId:guid}/slots")]
    [DataOn(DataSource.RouteId, "productId")]
    [ProducesResponseType(typeof(CreateSlotsResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CreateSlotsResponse>> Create(
        Guid productId,
        [FromBody] CreateSlotsRequest request,
        CancellationToken cancellationToken)
    {
        var result = await slots
            .CreateAsync(productId, request, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        // Points at the range just created rather than at a single resource: a bulk create has
        // no one slot to be the created entity.
        return Created(
            $"/api/v1/products/{productId}/slots?from={Uri.EscapeDataString(result.Value.FirstStartsAt.ToString("O"))}",
            result.Value);
    }

    /// <summary>Lists a product's slots in start order.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="from">Earliest start to include, in UTC. Omit for no lower bound.</param>
    /// <param name="to">Latest start to include, exclusive, in UTC. Omit for no upper bound.</param>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of slots.</returns>
    /// <response code="200">A page of slots, earliest first, including cancelled ones.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    /// <response code="422">The cursor was not one this API issued.</response>
    [HttpGet("products/{productId:guid}/slots")]
    [DataOn(DataSource.RouteId, "productId")]
    [ProducesResponseType(typeof(Page<SlotResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<Page<SlotResponse>>> List(
        Guid productId,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await slots
            .ListAsync(productId, from, to, cursor, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Reads one slot.</summary>
    /// <param name="id">The slot id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The slot.</returns>
    /// <response code="200">The slot. The ETag header carries its concurrency token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such slot in the caller's organization.</response>
    [HttpGet("slots/{id:guid}")]
    [ProducesResponseType(typeof(SlotResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SlotResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var result = await slots.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Moves one slot and its sales window.</summary>
    /// <param name="id">The slot id.</param>
    /// <param name="request">The requested times.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated slot.</returns>
    /// <remarks>
    /// Requires <c>If-Match</c> carrying the ETag from a prior read. Corrects one occurrence;
    /// it does not change the rule that generated it. A cancelled slot cannot be moved.
    /// </remarks>
    /// <response code="200">The slot was moved.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such slot in the caller's organization.</response>
    /// <response code="409">The slot is cancelled and cannot be changed.</response>
    /// <response code="412">The supplied ETag is stale. Re-read the slot and retry.</response>
    /// <response code="422">The requested times were unusable.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPatch("slots/{id:guid}")]
    [ProducesResponseType(typeof(SlotResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<SlotResponse>> Update(
        Guid id,
        [FromBody] UpdateSlotRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await slots
            .UpdateAsync(id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Calls a slot off, and queues its tickets and refunds for clean-up.</summary>
    /// <param name="id">The occurrence that is not happening.</param>
    /// <param name="request">Why.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The clean-up's starting progress.</returns>
    /// <remarks>
    /// Returns 202, not 200. The slot is cancelled the moment this returns -- nothing more can be
    /// sold for it, and the cancellation is announced to the channels that sold it -- but voiding
    /// every ticket and refunding every order runs in the background, in batches of 100. A
    /// sold-out slot can carry thousands of admissions and as many provider calls.
    ///
    /// Poll <c>GET /slots/{id}/cancellation</c> for progress. Cancelling a slot that is already
    /// cancelled returns the existing progress rather than starting again.
    ///
    /// A slot with tickets cannot be deleted, only cancelled (spec section 12.4): the admissions
    /// and refunds have to stay on the record.
    /// </remarks>
    /// <response code="202">The slot is cancelled; the clean-up is queued.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such slot in the caller's organization.</response>
    /// <response code="422">No reason was given.</response>
    [HttpPost("slots/{id:guid}/cancel")]
    [ProducesResponseType(typeof(SlotCancellationResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SlotCancellationResponse>> Cancel(
        Guid id,
        [FromBody] CancelSlotRequest request,
        CancellationToken cancellationToken)
    {
        var result = await cancellations
            .CancelAsync(id, request, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Accepted(result.Value);
    }

    /// <summary>Reads how far a slot's cancellation clean-up has got.</summary>
    /// <param name="id">The cancelled slot.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The progress.</returns>
    /// <remarks>
    /// Counts of admissions voided, orders refunded and refunds the provider refused. A refund
    /// counted as failed is in the finance queue and the admission stays void: money is owed, not
    /// tickets (spec section 11).
    /// </remarks>
    /// <response code="200">The current progress.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such slot, or it has not been cancelled.</response>
    [HttpGet("slots/{id:guid}/cancellation")]
    [ProducesResponseType(typeof(SlotCancellationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SlotCancellationResponse>> GetCancellation(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await cancellations
            .GetProgressAsync(id, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
