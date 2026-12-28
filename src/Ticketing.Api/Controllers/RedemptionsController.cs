using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Tickets;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Gate validation (spec section 10).
/// </summary>
/// <param name="redemptions">Redemption use cases.</param>
/// <param name="batches">Offline batch upload.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/redemptions")]
[DataOn(DataSource.Service)]
[Authorize(Policy = Policies.RedeemTickets)]
[EnableRateLimiting(RateLimitPolicies.Redeem)]
public sealed class RedemptionsController(
    RedemptionService redemptions,
    BatchRedemptionService batches) : TicketingControllerBase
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

    /// <summary>Uploads scans a device queued while offline.</summary>
    /// <param name="request">What it read, and which device read it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One outcome per uploaded scan, in the order they were sent.</returns>
    /// <remarks>
    /// Applied in the devices own timestamp order rather than upload order, so the earliest scan
    /// wins within a batch (spec section 10). Where another device has already uploaded an
    /// admission for the same ticket, this scan is flagged as a duplicate even if its timestamp
    /// is earlier: re-attributing an admission would rewrite a gate report somebody may already
    /// have read, and device clocks are not synchronised. Both scans are recorded with their own
    /// times so the report shows which gate was first.
    /// </remarks>
    /// <response code="200">The outcomes, including duplicates and refusals.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller may not redeem, or its token carries no venue.</response>
    /// <response code="422">The request named no device.</response>
    [HttpPost("batch")]
    [ProducesResponseType(typeof(RedeemBatchResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RedeemBatchResponse>> Batch(
        [FromBody] RedeemBatchRequest request,
        CancellationToken cancellationToken)
    {
        var result = await batches.UploadAsync(request, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
