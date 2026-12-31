using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Catalog;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// What is on sale, for whoever is selling it (ADR 0029).
/// </summary>
/// <remarks>
/// <para>
/// Separate from <c>ProductsController</c>, which is gated whole on <c>ProductManager</c>, because
/// a shopper is not a product manager and must never need to be one to see a listing. Before this
/// existed there was no way for a storefront to read the catalog at all.
/// </para>
/// <para>
/// Read-only, and published-only. The filtering is <c>CatalogService</c>'s job rather than this
/// controller's: "never show a draft" is a rule, and a rule expressed as a controller argument is
/// one forgotten parameter away from publishing an organization's unfinished work.
/// </para>
/// <para>
/// Still <c>[Authorize]</c>. Every caller of this API holds a token — a first-party storefront
/// through the web client, a partner through client credentials — and the organization a listing
/// belongs to is read from that token, never from the URL. There is deliberately no anonymous
/// catalog: it would have to name its tenant in the route, and tenant scoping that comes from the
/// request rather than the token is what invariant 7 forbids.
/// </para>
/// </remarks>
/// <param name="catalog">Shopper-facing catalog reads.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/catalog")]
[DataOn(DataSource.EveryShard)]
[Authorize]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class CatalogController(CatalogService catalog) : TicketingControllerBase
{
    /// <summary>Lists what is on sale.</summary>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="limit">Page size, at most 200.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One page of published products.</returns>
    /// <remarks>
    /// Drafts and archived products are not listed, and are indistinguishable from products that
    /// do not exist.
    /// </remarks>
    /// <response code="200">One page of products.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="422">The cursor was malformed.</response>
    [HttpGet("products")]
    [ProducesResponseType(typeof(Page<CatalogProductResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<Page<CatalogProductResponse>>> ListProducts(
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await catalog
            .ListProductsAsync(cursor, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Reads one product that is on sale.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The product, with its venue's name and time zone.</returns>
    /// <response code="200">The product.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such product on sale in the caller's organization.</response>
    [HttpGet("products/{id:guid}")]
    [DataOn(DataSource.RouteId, "id")]
    [ProducesResponseType(typeof(CatalogProductResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CatalogProductResponse>> GetProduct(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await catalog.GetProductAsync(id, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Lists a product's occurrences that are still to come.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="limit">Page size, at most 200.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One page of slots, soonest first.</returns>
    /// <remarks>
    /// Past and cancelled occurrences are left out. <c>isOnSaleNow</c> is decided by the server's
    /// clock, so a storefront does not have to trust the visitor's.
    /// </remarks>
    /// <response code="200">One page of slots.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such product on sale in the caller's organization.</response>
    [HttpGet("products/{id:guid}/slots")]
    [DataOn(DataSource.RouteId, "id")]
    [ProducesResponseType(typeof(Page<CatalogSlotResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Page<CatalogSlotResponse>>> ListSlots(
        Guid id,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await catalog
            .ListSlotsAsync(id, cursor, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Lists the tickets on sale for a product.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="limit">Page size, at most 200.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One page of ticket types.</returns>
    /// <remarks>
    /// A listed price is what to show; a quote is what settles it at checkout, because rules and
    /// promotions apply there (spec section 7).
    /// </remarks>
    /// <response code="200">One page of ticket types.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such product on sale in the caller's organization.</response>
    [HttpGet("products/{id:guid}/ticket-types")]
    [DataOn(DataSource.RouteId, "id")]
    [ProducesResponseType(typeof(Page<CatalogTicketTypeResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Page<CatalogTicketTypeResponse>>> ListTicketTypes(
        Guid id,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await catalog
            .ListTicketTypesAsync(id, cursor, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
