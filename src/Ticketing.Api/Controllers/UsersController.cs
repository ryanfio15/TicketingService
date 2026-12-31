using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Admin;
using Ticketing.Application.Common;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// User and role administration (spec section 12.6).
/// </summary>
/// <param name="users">User use cases.</param>
/// <remarks>
/// These endpoints manage this organization's **record** of a person: that they were provisioned
/// here, the roles they were approved for, and whether their access has been withdrawn.
/// Identities and role grants themselves live in the OIDC provider, and no credential is stored
/// here.
///
/// One consequence is worth knowing before using these endpoints: because authorization reads
/// the token's role claims, changing roles here records what was approved but does not change
/// what the person can do until the provider's roles change too. Disabling, by contrast, takes
/// effect immediately. See ADR 0004 for the boundary, the reasoning and what is deferred to M4.
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/users")]
[DataOn(DataSource.Control)]
[Authorize(Policy = Policies.OrgAdmin)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class UsersController(AppUserService users) : TicketingControllerBase
{
    /// <summary>Gives an existing provider identity access to this organization.</summary>
    /// <param name="request">The subject, profile and roles.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created user record.</returns>
    /// <remarks>
    /// Takes the identity provider's <c>sub</c> for someone who already exists there. This
    /// endpoint grants access to an existing identity; it does not create one and does not send
    /// an invitation. Inviting by email arrives with the provider adapter in M4 as an additive
    /// change (ADR 0004).
    /// </remarks>
    /// <response code="201">Access was granted and the record created, active.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="409">This organization already has a record for that subject.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    [HttpPost]
    [ProducesResponseType(typeof(AppUserResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<AppUserResponse>> Create(
        [FromBody] CreateAppUserRequest request,
        CancellationToken cancellationToken)
    {
        var result = await users.CreateAsync(request, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Reads one user.</summary>
    /// <param name="id">The user record id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The user.</returns>
    /// <response code="200">The user. The ETag header carries its concurrency token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such user in the caller's organization.</response>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(AppUserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AppUserResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var result = await users.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Lists the organization's users.</summary>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of users.</returns>
    /// <response code="200">A page of users, including disabled ones.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="422">The cursor was not one this API issued.</response>
    [HttpGet]
    [ProducesResponseType(typeof(Page<AppUserResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<Page<AppUserResponse>>> List(
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await users.ListAsync(cursor, limit, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Updates a user's display name and contact address.</summary>
    /// <param name="id">The user record id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated user.</returns>
    /// <remarks>Requires <c>If-Match</c>. The provider subject is not editable.</remarks>
    /// <response code="200">The user was updated.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such user in the caller's organization.</response>
    /// <response code="412">The supplied ETag is stale. Re-read the user and retry.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(AppUserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<AppUserResponse>> Update(
        Guid id,
        [FromBody] UpdateAppUserRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await users
            .UpdateAsync(id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Replaces a user's roles.</summary>
    /// <param name="id">The user record id.</param>
    /// <param name="request">The complete new role set.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated user.</returns>
    /// <remarks>
    /// The body is the complete set of roles, not a delta, so a change is reviewed and audited
    /// as "these are now their roles". The organization's last active OrgAdmin cannot lose the
    /// role: there would be nobody left able to grant it back.
    /// </remarks>
    /// <response code="200">The roles were replaced.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such user in the caller's organization.</response>
    /// <response code="409">This would remove the organization's last administrator.</response>
    /// <response code="422">A role name was unknown, or the set was empty.</response>
    [HttpPut("{id:guid}/roles")]
    [ProducesResponseType(typeof(AppUserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<AppUserResponse>> ReplaceRoles(
        Guid id,
        [FromBody] ReplaceRolesRequest request,
        CancellationToken cancellationToken)
    {
        var result = await users
            .ReplaceRolesAsync(id, request, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Withdraws a user's access.</summary>
    /// <param name="id">The user record id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The disabled user.</returns>
    /// <remarks>
    /// Sets the record to Disabled, which is the authoritative statement that this person may no
    /// longer act, and takes effect on their very next request: every authorized endpoint checks
    /// this status, so an access token issued before the change stops working immediately rather
    /// than when it expires.
    ///
    /// What remains deferred to M4 is revoking their sessions at the identity provider, so a
    /// disabled person can still obtain a fresh token there — which this API will also refuse
    /// (ADR 0004).
    ///
    /// The organization's last active administrator cannot be disabled.
    /// </remarks>
    /// <response code="200">The user is disabled, or already was.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such user in the caller's organization.</response>
    /// <response code="409">This would disable the organization's last administrator.</response>
    [HttpPost("{id:guid}/disable")]
    [ProducesResponseType(typeof(AppUserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AppUserResponse>> Disable(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await users.DisableAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Restores a disabled user's access.</summary>
    /// <param name="id">The user record id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The enabled user.</returns>
    /// <response code="200">The user is active, or already was.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="404">No such user in the caller's organization.</response>
    [HttpPost("{id:guid}/enable")]
    [ProducesResponseType(typeof(AppUserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AppUserResponse>> Enable(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await users.EnableAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }
}
