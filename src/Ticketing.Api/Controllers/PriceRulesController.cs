using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Pricing;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Pricing rule administration for a product (spec sections 4 and 7).
/// </summary>
/// <param name="rules">Pricing rule use cases.</param>
/// <remarks>
/// Rules are configuration, not records of events, so they can be edited and deleted. Doing so
/// never changes a completed order: prices are frozen onto each order line at checkout, and
/// refunds use the frozen breakdown (CLAUDE.md invariant 4). Every change is audited.
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/products/{productId:guid}/price-rules")]
[DataOn(DataSource.RouteId, "productId")]
[Authorize(Policy = Policies.ProductManager)]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class PriceRulesController(PriceRuleService rules) : TicketingControllerBase
{
    /// <summary>Creates a pricing rule on a product.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="request">The rule's configuration.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created rule.</returns>
    /// <remarks>
    /// Stage 1 (base price) is not configurable: that is the ticket type's own price, and a rule
    /// there would be a second, competing source of truth for what a ticket costs.
    ///
    /// `isStackable` decides whether later rules in the same stage still apply. Most discounts are
    /// non-stackable, because two stacking percentages compound into a figure neither author
    /// intended; most fees are stackable.
    /// </remarks>
    /// <response code="201">The rule was created.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    /// <response code="409">The product is archived and read-only.</response>
    /// <response code="422">The rule's configuration is not valid.</response>
    [HttpPost]
    [ProducesResponseType(typeof(PriceRuleResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PriceRuleResponse>> Create(
        Guid productId,
        [FromBody] CreatePriceRuleRequest request,
        CancellationToken cancellationToken)
    {
        var result = await rules.CreateAsync(productId, request, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return CreatedAtAction(
            nameof(List),
            new { version = RouteData.Values["version"], productId },
            result.Value);
    }

    /// <summary>Lists a product's pricing rules.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Every rule on the product, in stage then priority order.</returns>
    /// <remarks>
    /// Includes deactivated rules, so an administrator can see what is switched off rather than
    /// mistaking it for something never configured.
    /// </remarks>
    /// <response code="200">The product's rules.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager role.</response>
    /// <response code="404">No such product in the caller's organization.</response>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PriceRuleResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<PriceRuleResponse>>> List(
        Guid productId,
        CancellationToken cancellationToken)
    {
        var result = await rules.ListAsync(productId, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Changes what a pricing rule does.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The rule id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated rule.</returns>
    /// <remarks>
    /// Requires `If-Match`. Stage and kind are not editable: changing either makes it a different
    /// rule, which the audit trail should show as a deletion and a creation.
    /// </remarks>
    /// <response code="200">The rule was updated.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager role.</response>
    /// <response code="404">No such rule on that product.</response>
    /// <response code="412">The supplied ETag is stale. Re-read the rule and retry.</response>
    /// <response code="422">The requested configuration is not valid.</response>
    /// <response code="428">The If-Match header is required and was not supplied.</response>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(PriceRuleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<PriceRuleResponse>> Update(
        Guid productId,
        Guid id,
        [FromBody] UpdatePriceRuleRequest request,
        CancellationToken cancellationToken)
    {
        var ifMatch = ReadIfMatch();
        if (ifMatch.IsFailure)
        {
            return Problem(ifMatch.Error);
        }

        var result = await rules
            .UpdateAsync(productId, id, request, ifMatch.Value, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        SetETag(result.Value.ETag);

        return Ok(result.Value);
    }

    /// <summary>Deletes a pricing rule.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The rule id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>No content.</returns>
    /// <remarks>
    /// A hard delete, which is safe because prices are frozen onto each order line at checkout:
    /// removing a rule cannot change what any buyer was charged. The audit row keeps what the rule
    /// used to do. To stop a rule applying while keeping it, set `isActive` to false instead.
    /// </remarks>
    /// <response code="204">The rule was deleted.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the ProductManager role.</response>
    /// <response code="404">No such rule on that product.</response>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Delete(
        Guid productId,
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await rules.DeleteAsync(productId, id, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : NoContent();
    }
}
