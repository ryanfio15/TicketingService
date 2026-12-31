using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Common;
using Ticketing.Application.Partners;
using Ticketing.Application.Webhooks;
using Ticketing.Contracts;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Partner onboarding: resellers and online travel agents (spec section 12.6).
/// </summary>
/// <remarks>
/// OrgAdmin only, for the reason spec section 5 gives: "Everything in the organization,
/// including users and partners." Issuing credentials in particular grants a third party the
/// ability to sell, which is not an operational task.
/// </remarks>
/// <param name="partners">Partner use cases.</param>
/// <param name="webhooks">Webhook delivery inspection and replay.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/partners")]
[DataOn(DataSource.Control)]
[Authorize(Policy = Policies.OrgAdmin)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class PartnersController(
    PartnerService partners,
    WebhookAdminService webhooks) : TicketingControllerBase
{
    /// <summary>Creates a partner.</summary>
    /// <param name="request">The partner to create.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created partner.</returns>
    /// <remarks>
    /// Step 1 of spec section 12.6. The partner starts in <c>Onboarding</c> and cannot be
    /// activated until credentials have been issued.
    /// </remarks>
    /// <response code="201">The partner was created.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    [HttpPost]
    [ProducesResponseType(typeof(PartnerResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PartnerResponse>> Create(
        [FromBody] CreatePartnerRequest request,
        CancellationToken cancellationToken)
    {
        var result = await partners.CreateAsync(request, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Reads one partner.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The partner.</returns>
    /// <response code="200">The partner. Carries no secret of any kind.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such partner in the caller's organization.</response>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(PartnerResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PartnerResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var result = await partners.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Lists partners.</summary>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of partners.</returns>
    /// <response code="200">A page of partners.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="422">The cursor was not one this API issued.</response>
    [HttpGet]
    [ProducesResponseType(typeof(Page<PartnerResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<Page<PartnerResponse>>> List(
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await partners.ListAsync(cursor, limit, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Updates a partner's commercial record.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated partner.</returns>
    /// <remarks>Requires <c>If-Match</c>. The payment mode is not editable.</remarks>
    /// <response code="200">The partner was updated.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such partner in the caller's organization.</response>
    /// <response code="412">The supplied ETag is stale. Re-read the partner and retry.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(PartnerResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<PartnerResponse>> Update(
        Guid id,
        [FromBody] UpdatePartnerRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await partners
            .UpdateAsync(id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Issues or rotates the partner's credentials.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The client id, the secret, and where to exchange them.</returns>
    /// <remarks>
    /// Step 3 of spec section 12.6. **The secret is returned exactly once** and is stored hashed
    /// at the identity provider and not at all here, so a lost secret is rotated rather than
    /// recovered.
    ///
    /// Calling this on a partner that already has credentials rotates them: the previous secret
    /// stops working immediately, so an integration still using it will start failing
    /// authentication the moment this returns.
    /// </remarks>
    /// <response code="200">Credentials issued or rotated. The only time the secret is returned.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such partner in the caller's organization.</response>
    /// <response code="502">
    /// The identity provider refused or could not be reached. Nothing was changed; retry.
    /// </response>
    [HttpPost("{id:guid}/credentials")]
    [ProducesResponseType(typeof(IssuedCredentialsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<IssuedCredentialsResponse>> IssueCredentials(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await partners
            .IssueCredentialsAsync(id, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Registers or replaces the partner's webhook endpoint.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="request">The HTTPS endpoint, and optionally the signing secret.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The registration, with its secret returned once.</returns>
    /// <remarks>
    /// Step 5 of spec section 12.6. Deliveries carry an <c>X-Signature</c> header holding the
    /// HMAC-SHA256 of the body under this secret, so a receiver can tell a real delivery from a
    /// forged one. Supply a secret of at least 32 characters, or omit it to have one generated.
    /// </remarks>
    /// <response code="200">The webhook was registered. The only time the secret is returned.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such partner in the caller's organization.</response>
    /// <response code="422">The URL was not an absolute HTTPS URL, or the secret was too short.</response>
    [HttpPut("{id:guid}/webhook")]
    [ProducesResponseType(typeof(RegisteredWebhookResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RegisteredWebhookResponse>> RegisterWebhook(
        Guid id,
        [FromBody] RegisterWebhookRequest request,
        CancellationToken cancellationToken)
    {
        var result = await partners
            .RegisterWebhookAsync(id, request, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Takes the partner live.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The partner.</returns>
    /// <remarks>
    /// Step 6 of spec section 12.6, and refused until credentials exist. A webhook is not
    /// required: a partner may legitimately poll instead of subscribing.
    /// </remarks>
    /// <response code="200">The partner is active.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such partner in the caller's organization.</response>
    /// <response code="409">The partner has no credentials yet.</response>
    [HttpPost("{id:guid}/activate")]
    [ProducesResponseType(typeof(PartnerResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PartnerResponse>> Activate(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await partners.ActivateAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Stops the partner.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The partner.</returns>
    /// <remarks>
    /// Admissions already sold stay valid. Suspending the partner does not by itself suspend its
    /// channel: that is a separate call, because an operator pausing a commercial relationship and
    /// one closing a sales route are doing different things.
    /// </remarks>
    /// <response code="200">The partner is suspended.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such partner in the caller's organization.</response>
    [HttpPost("{id:guid}/suspend")]
    [ProducesResponseType(typeof(PartnerResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PartnerResponse>> Suspend(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await partners.SuspendAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Lists the partner's webhook deliveries, newest first.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="status">
    /// Only deliveries in this state. Pass <c>DeadLettered</c> for the dead-letter list.
    /// </param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The deliveries.</returns>
    /// <remarks>
    /// Spec section 8's inspectable dead-letter list. The payload is deliberately not included:
    /// this is read to find out what failed and why, and returning every body would make the
    /// common case slow and turn an operational endpoint into a way to read order data.
    /// </remarks>
    /// <response code="200">The deliveries.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such partner in the caller's organization.</response>
    [HttpGet("{id:guid}/webhook/deliveries")]
    [DataOn(DataSource.EveryShard)]
    [ProducesResponseType(typeof(IReadOnlyList<WebhookDeliveryResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<WebhookDeliveryResponse>>> ListDeliveries(
        Guid id,
        [FromQuery] WebhookDeliveryStatus? status,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await webhooks
            .ListAsync(id, status, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Replays a dead-lettered delivery.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="deliveryId">The delivery to replay.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The requeued delivery.</returns>
    /// <remarks>
    /// Only a dead-lettered delivery can be replayed: replaying a delivered one would send a
    /// duplicate nobody asked for, and replaying a pending one would race the worker already
    /// handling it. The delivery is re-addressed to the partner's current endpoint, because the
    /// usual reason a batch dead-lettered is that the old one was wrong.
    /// </remarks>
    /// <response code="200">The delivery is queued again and due immediately.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such partner or delivery in the caller's organization.</response>
    /// <response code="409">The delivery is not dead-lettered, so there is nothing to replay.</response>
    [HttpPost("{id:guid}/webhook/deliveries/{deliveryId:guid}/replay")]
    [DataOn(DataSource.Service)]
    [ProducesResponseType(typeof(WebhookDeliveryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<WebhookDeliveryResponse>> ReplayDelivery(
        Guid id,
        Guid deliveryId,
        CancellationToken cancellationToken)
    {
        var result = await webhooks
            .ReplayAsync(id, deliveryId, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
