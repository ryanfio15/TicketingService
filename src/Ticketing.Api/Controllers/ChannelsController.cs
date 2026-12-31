using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Channels;
using Ticketing.Application.Common;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Channel administration: the routes to market a sale can arrive through (spec section 8).
/// </summary>
/// <remarks>
/// OrgAdmin only. A channel decides what a reseller may sell, at what price tier and under
/// whose payment terms, which is the same class of authority as users and partners rather than
/// the catalogue editing a ProductManager does (spec section 5).
/// </remarks>
/// <param name="channels">Channel use cases.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/channels")]
[DataOn(DataSource.Control)]
[Authorize(Policy = Policies.OrgAdmin)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class ChannelsController(ChannelService channels) : TicketingControllerBase
{
    /// <summary>Creates a channel. It starts suspended.</summary>
    /// <param name="request">The channel to create.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created channel.</returns>
    /// <remarks>
    /// A new channel is <c>Suspended</c> and sells nothing until <c>POST /channels/{id}/activate</c>.
    /// Spec section 12.6 makes activation the last step of partner onboarding, after credentials
    /// and a webhook are in place, which cannot be enforced if creating one also opens it.
    /// </remarks>
    /// <response code="201">The channel was created. The ETag header carries its concurrency token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="409">Another channel in the organization already uses that code.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    [HttpPost]
    [ProducesResponseType(typeof(ChannelResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ChannelResponse>> Create(
        [FromBody] CreateChannelRequest request,
        CancellationToken cancellationToken)
    {
        var result = await channels.CreateAsync(request, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Reads one channel.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The channel.</returns>
    /// <response code="200">The channel. The ETag header carries its concurrency token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such channel in the caller's organization.</response>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ChannelResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ChannelResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var result = await channels.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Lists channels.</summary>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of channels.</returns>
    /// <response code="200">A page of channels, with a cursor for the next page when one exists.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="422">The cursor was not one this API issued.</response>
    [HttpGet]
    [ProducesResponseType(typeof(Page<ChannelResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<Page<ChannelResponse>>> List(
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await channels.ListAsync(cursor, limit, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Updates a channel's name and selling settings.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated channel.</returns>
    /// <remarks>
    /// Requires <c>If-Match</c> carrying the ETag from a prior read. The type and the code are
    /// not editable: both appear in orders already placed and reports already run.
    /// </remarks>
    /// <response code="200">The channel was updated. The ETag header carries the new token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such channel in the caller's organization.</response>
    /// <response code="412">The supplied ETag is stale. Re-read the channel and retry.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(ChannelResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<ChannelResponse>> Update(
        Guid id,
        [FromBody] UpdateChannelRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await channels
            .UpdateAsync(id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Replaces which products a channel may sell.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="request">The catalogue to set.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated channel.</returns>
    /// <remarks>
    /// The whole set is replaced rather than merged, so withdrawing the last product is
    /// expressible. Requires <c>If-Match</c>.
    /// </remarks>
    /// <response code="200">The catalogue was replaced. The ETag header carries the new token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such channel in the caller's organization.</response>
    /// <response code="412">The supplied ETag is stale. Re-read the channel and retry.</response>
    /// <response code="422">A listed product does not exist, or the mode forbids a listing.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPut("{id:guid}/catalog")]
    [ProducesResponseType(typeof(ChannelResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<ChannelResponse>> SetCatalog(
        Guid id,
        [FromBody] SetChannelCatalogRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await channels
            .SetCatalogAsync(id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Links a channel to the partner that sells through it.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="request">The partner to link.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated channel.</returns>
    /// <remarks>
    /// The partner then receives webhooks for the channel's sales, and they appear on its statement.
    /// Link the channel before issuing the partner's credentials: the credentials name the channel, so
    /// ones issued earlier must be issued again. Requires <c>If-Match</c>.
    /// </remarks>
    /// <response code="200">The channel is linked. The ETag header carries the new token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such channel or partner in the caller's organization.</response>
    /// <response code="409">
    /// The partner already has another channel, or this channel has orders or a partner with
    /// credentials and can no longer move.
    /// </response>
    /// <response code="412">The supplied ETag is stale. Re-read the channel and retry.</response>
    /// <response code="422">The channel is not a Partner channel, or no partner was named.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPut("{id:guid}/partner")]
    [ProducesResponseType(typeof(ChannelResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<ChannelResponse>> SetPartner(
        Guid id,
        [FromBody] SetChannelPartnerRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await channels
            .SetPartnerAsync(id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Lets the channel open new carts (spec section 12.6, step 6).</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The channel.</returns>
    /// <remarks>
    /// Idempotent, and deliberately without <c>If-Match</c>: an operator reopening a channel
    /// should not be refused because somebody renamed it since they last read it.
    /// </remarks>
    /// <response code="200">The channel is active.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such channel in the caller's organization.</response>
    [HttpPost("{id:guid}/activate")]
    [ProducesResponseType(typeof(ChannelResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ChannelResponse>> Activate(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await channels.ActivateAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Stops the channel opening new carts.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The channel.</returns>
    /// <remarks>
    /// Takes effect on the next cart. Admissions already sold stay valid and carts already open
    /// may still check out, because their inventory is held and their money may be moving
    /// (spec section 8).
    /// </remarks>
    /// <response code="200">The channel is suspended.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such channel in the caller's organization.</response>
    [HttpPost("{id:guid}/suspend")]
    [ProducesResponseType(typeof(ChannelResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ChannelResponse>> Suspend(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await channels.SuspendAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }
}
