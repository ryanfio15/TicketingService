using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Product administration: create, configure, publish and archive (spec section 12).
/// </summary>
/// <param name="products">Product use cases.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/products")]
[DataOn(DataSource.RouteId, "id")]
[Authorize(Policy = Policies.ProductManager)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class ProductsController(ProductService products) : TicketingControllerBase
{
    /// <summary>Creates a product in Draft.</summary>
    /// <param name="request">The product to create.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created product.</returns>
    /// <response code="201">The product was created, in Draft. It is not yet sellable.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">The referenced venue does not exist in this organization.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    [HttpPost]
    [DataOn(DataSource.Service)]
    [ProducesResponseType(typeof(ProductResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ProductResponse>> Create(
        [FromBody] CreateProductRequest request,
        CancellationToken cancellationToken)
    {
        var result = await products.CreateAsync(request, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Reads one product.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The product.</returns>
    /// <response code="200">The product. The ETag header carries its concurrency token.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ProductResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProductResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        var result = await products.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Lists products.</summary>
    /// <param name="venueId">Restrict to one venue.</param>
    /// <param name="status">Restrict to Draft, Published or Archived.</param>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of products.</returns>
    /// <response code="200">A page of products, with a cursor for the next page when one exists.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="422">The cursor was not one this API issued.</response>
    [HttpGet]
    [DataOn(DataSource.EveryShard)]
    [ProducesResponseType(typeof(Page<ProductResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<Page<ProductResponse>>> List(
        [FromQuery] Guid? venueId,
        [FromQuery] ProductStatus? status,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await products
            .ListAsync(venueId, status, cursor, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Updates a product's descriptive fields.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated product.</returns>
    /// <remarks>Requires <c>If-Match</c> carrying the ETag from a prior read.</remarks>
    /// <response code="200">The product was updated.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    /// <response code="409">The product is archived and cannot be changed.</response>
    /// <response code="412">The supplied ETag is stale. Re-read the product and retry.</response>
    /// <response code="422">The request was well formed but broke a business rule.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(ProductResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<ProductResponse>> Update(
        Guid id,
        [FromBody] UpdateProductRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await products
            .UpdateAsync(id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Publishes a product, making it sellable.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="request">Optional details. The body can be left out.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The published product.</returns>
    /// <remarks>
    /// Checks the product is sellable first: at least one ticket type, every ticket type priced,
    /// at least one future slot, and capacity above zero. Idempotent, so a retry after a dropped
    /// response succeeds rather than conflicting.
    ///
    /// For a popular event, send <c>expectedOrdersPerSecond</c> at least a day before its sales open, so that there
    /// is room for the rush. Publish again to change it.
    /// </remarks>
    /// <response code="200">The product is published, or already was.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    /// <response code="409">The product is not sellable yet, or is archived. The code says which rule failed.</response>
    /// <response code="422">The expected number of orders is out of range.</response>
    [HttpPost("{id:guid}/publish")]
    [ProducesResponseType(typeof(ProductResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ProductResponse>> Publish(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] PublishProductRequest? request,
        CancellationToken cancellationToken)
    {
        var result = await products.PublishAsync(id, request, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Archives a product. Existing tickets stay valid.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The archived product.</returns>
    /// <response code="200">The product is archived, or already was.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager or OrgAdmin role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    [HttpPost("{id:guid}/archive")]
    [ProducesResponseType(typeof(ProductResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProductResponse>> Archive(Guid id, CancellationToken cancellationToken)
    {
        var result = await products.ArchiveAsync(id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }
}
