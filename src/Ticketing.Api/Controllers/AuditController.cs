using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Auditing;
using Ticketing.Application.Common;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// The audit trail: who changed what, and when (spec section 12, CLAUDE.md invariant 9).
/// </summary>
/// <param name="audit">Audit log reads.</param>
/// <remarks>
/// Administrators only. The trail names the people who performed each action, which is more
/// sensitive than the records it describes, so it is not opened to the roles that can write
/// those records.
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/audit")]
[DataOn(DataSource.EveryShard)]
[Authorize(Policy = Policies.OrgAdmin)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class AuditController(AuditService audit) : TicketingControllerBase
{
    /// <summary>Reads the audit trail, most recent first.</summary>
    /// <param name="entity">Restrict to one entity type, e.g. <c>Product</c> or <c>Venue</c>.</param>
    /// <param name="entityId">
    /// Restrict to one row's trail. Requires <paramref name="entity"/>, so an id cannot match
    /// across entity types.
    /// </param>
    /// <param name="from">Earliest timestamp to include, in UTC.</param>
    /// <param name="to">Latest timestamp to include, exclusive, in UTC.</param>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of audit entries.</returns>
    /// <remarks>
    /// Entries are append-only and are never updated or deleted, so a page read twice returns
    /// the same rows. There is no write endpoint: entries are recorded by the actions they
    /// describe, inside the same transaction.
    /// </remarks>
    /// <response code="200">A page of audit entries, newest first.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the OrgAdmin role.</response>
    /// <response code="422">An entityId was given without an entity, or the cursor was invalid.</response>
    [HttpGet]
    [ProducesResponseType(typeof(Page<AuditEntryResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<Page<AuditEntryResponse>>> List(
        [FromQuery] string? entity,
        [FromQuery] string? entityId,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await audit
            .ListAsync(entity, entityId, from, to, cursor, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
