using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ticketing.Api.Authentication;
using Ticketing.Application.Tickets;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Gate validation (spec section 10).
/// </summary>
/// <param name="redemptions">Redemption use cases.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/redemptions")]
[Authorize(Policy = Policies.RedeemTickets)]
public sealed class RedemptionsController(RedemptionService redemptions) : TicketingControllerBase
{
    /// <summary>Scans a ticket at a gate.</summary>
    /// <param name="request">What the device read, and which device read it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the gate should do, and why.</returns>
    /// <remarks>
    /// Answers <c>200</c> whether or not the holder gets in. Spec section 10 makes rejection a
    /// normal outcome: a gate needs to show its operator "already redeemed at 19:12, gate 3",
    /// which is a result to display rather than an error to handle. Reserving non-2xx for
    /// requests that could not be processed at all also keeps a venue's refusal rate out of the
    /// API's error metrics, where it would look like a fault.
    ///
    /// The venue is taken from the device's <c>venue_id</c> claim and never from this body, so a
    /// scanner cannot admit another venue's tickets by asking.
    /// </remarks>
    /// <response code="200">The decision, accepted or not.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller may not redeem, or its token carries no venue.</response>
    /// <response code="422">The request was unusable, for example with no device id.</response>
    [HttpPost]
    [ProducesResponseType(typeof(RedemptionOutcome), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RedemptionOutcome>> Scan(
        [FromBody] RedeemRequest request,
        CancellationToken cancellationToken)
    {
        var result = await redemptions
            .ScanAsync(request, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
