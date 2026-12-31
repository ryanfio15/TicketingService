using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Platform;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// The platform plane: every organization on this deployment, for the people who run it
/// (ADR 0031).
/// </summary>
/// <remarks>
/// <para>
/// A distinct prefix, as [ADR 0002](../../../docs/design/adr/0002-organization-provisioning.md)
/// decision 4 required, because everything under it deliberately sees past the tenant boundary
/// that the rest of this API enforces. The policy is <see cref="Policies.PlatformAdmin"/>, which
/// is not an organization role: an <c>OrgAdmin</c> token — the most privileged there is inside an
/// organization — is refused here, and a test asserts it.
/// </para>
/// <para>
/// Reads only, and it stays that way. ADR 0002 decision 1 forbids a tenant-creating endpoint in
/// any version, and provisioning belongs to the privileged command of ADR 0030; a platform
/// operator editing a tenant's data through here would also be doing it outside that tenant's
/// audit trail.
/// </para>
/// </remarks>
/// <param name="platform">Platform reads.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/platform")]
[DataOn(DataSource.EveryShard)]
[Authorize(Policy = Policies.PlatformAdmin)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class PlatformController(PlatformService platform) : TicketingControllerBase
{
    /// <summary>Lists every organization on this deployment.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The organizations, with how many venues and events each has.</returns>
    /// <remarks>
    /// Not paginated, deliberately. A deployment has tens of organizations, not thousands, and a
    /// cursor here would add a contract to maintain for a list that fits on one screen. If that
    /// ever stops being true it becomes a paginated endpoint and a new version of this one.
    /// </remarks>
    /// <response code="200">Every organization.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller is not a platform administrator.</response>
    [HttpGet("organizations")]
    [ProducesResponseType(typeof(IReadOnlyList<PlatformOrganizationResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<PlatformOrganizationResponse>>> ListOrganizations(
        CancellationToken cancellationToken) =>
        Ok(await platform.ListOrganizationsAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>Lists one organization's venues.</summary>
    /// <param name="id">The organization.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its venues.</returns>
    /// <response code="200">The venues. Empty when the organization has none, or does not exist.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller is not a platform administrator.</response>
    [HttpGet("organizations/{id:guid}/venues")]
    [ProducesResponseType(typeof(IReadOnlyList<PlatformVenueResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<PlatformVenueResponse>>> ListVenues(
        Guid id,
        CancellationToken cancellationToken) =>
        Ok(await platform.ListVenuesAsync(id, cancellationToken).ConfigureAwait(false));

    /// <summary>Lists one organization's events, across every database.</summary>
    /// <param name="id">The organization.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its events, each saying which database holds it.</returns>
    /// <response code="200">The events.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller is not a platform administrator.</response>
    [HttpGet("organizations/{id:guid}/products")]
    [ProducesResponseType(typeof(IReadOnlyList<PlatformProductResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<PlatformProductResponse>>> ListProducts(
        Guid id,
        CancellationToken cancellationToken) =>
        Ok(await platform.ListProductsAsync(id, cancellationToken).ConfigureAwait(false));

    /// <summary>Lists one event's occurrences, with their inventory.</summary>
    /// <param name="id">The organization that owns the event.</param>
    /// <param name="productId">The event.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its occurrences, soonest first.</returns>
    /// <remarks>
    /// The organization is part of the route rather than inferred from the event, so a caller
    /// cannot read an event by guessing its id: the query matches on both.
    /// </remarks>
    /// <response code="200">The occurrences.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller is not a platform administrator.</response>
    [HttpGet("organizations/{id:guid}/products/{productId:guid}/slots")]
    [ProducesResponseType(typeof(IReadOnlyList<PlatformSlotResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<PlatformSlotResponse>>> ListSlots(
        Guid id,
        Guid productId,
        CancellationToken cancellationToken) =>
        Ok(await platform.ListSlotsAsync(id, productId, cancellationToken).ConfigureAwait(false));
}
