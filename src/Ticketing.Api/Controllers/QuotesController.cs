using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Pricing;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Pricing a basket without holding inventory (spec sections 4 and 7).
/// </summary>
/// <param name="quotes">Quote use cases.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/quotes")]
[DataOn(DataSource.BodyId, "lines.slotId")]
[Authorize]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class QuotesController(QuoteService quotes) : TicketingControllerBase
{
    /// <summary>Prices a basket.</summary>
    /// <param name="request">The basket and any promo code.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The itemised quote.</returns>
    /// <remarks>
    /// **A quote is not a promise, and it holds no inventory.** Two consequences the client must
    /// handle:
    ///
    /// - The slot may sell out between the quote and the attempt to buy, so adding to a cart can
    ///   still be refused with `409 INVENTORY_INSUFFICIENT`.
    /// - Checkout prices the basket again. If a rule expired in between, it returns
    ///   `409 PRICE_CHANGED` with the new quote rather than silently charging the new total.
    ///
    /// Not holding inventory is deliberate: a buyer browsing prices must not be able to withhold
    /// units from everyone else.
    ///
    /// The selling channel comes from the token, never the body, so a client cannot quote at a
    /// partner's net rate by asking.
    /// </remarks>
    /// <response code="200">The itemised quote.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">A slot or ticket type in the basket does not exist.</response>
    /// <response code="409">
    /// A ticket type has no price, or the configured rules price a line below zero.
    /// </response>
    /// <response code="422">The basket was empty, or spanned more than one product.</response>
    [HttpPost]
    [ProducesResponseType(typeof(QuoteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<QuoteResponse>> Quote(
        [FromBody] QuoteRequest request,
        CancellationToken cancellationToken)
    {
        var result = await quotes.QuoteAsync(request, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
