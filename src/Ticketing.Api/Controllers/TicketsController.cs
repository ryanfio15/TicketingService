using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.Idempotency;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Api.Tickets;
using Ticketing.Application.Tickets;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Issued admissions and their barcodes (spec section 10).
/// </summary>
/// <param name="tickets">Ticket use cases.</param>
/// <param name="voids">Voiding use cases.</param>
/// <remarks>
/// Redemption lives on <c>POST /redemptions</c> rather than here, because a scan is an action a
/// gate performs rather than an edit to a ticket, and spec section 10 makes rejection a normal
/// 200 result instead of an error.
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/tickets")]
[DataOn(DataSource.RouteId, "id")]
[Authorize]
[EnableRateLimiting(RateLimitPolicies.Read)]
public sealed class TicketsController(
    TicketService tickets,
    VoidService voids) : TicketingControllerBase
{
    /// <summary>Returns the signed payload a QR should encode.</summary>
    /// <param name="id">The ticket id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The compact signed token.</returns>
    /// <remarks>
    /// The token is signed with the organization's ECDSA P-256 key (ADR 0008), so a scanner
    /// holding the matching public key can verify it with no network at all. It is produced on
    /// demand rather than stored: the payload is derived entirely from the ticket, and a stored
    /// copy would be a second thing to invalidate whenever a ticket is reissued.
    ///
    /// Content negotiated: <c>Accept: image/png</c> renders the QR, anything else returns the
    /// token as JSON for a caller that would rather draw its own. PDF is deliberately absent —
    /// a printable ticket is a document-layout problem rather than a barcode one, and it would
    /// bring templating and fonts for a feature nothing yet asks for.
    /// </remarks>
    /// <response code="200">The QR image, or the signed token as JSON.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="404">No such ticket in the caller's organization.</response>
    [HttpGet("{id:guid}/barcode")]
    [Produces("application/json", "image/png")]
    [ProducesResponseType(typeof(BarcodeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BarcodeResponse>> GetBarcode(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await tickets
            .GetBarcodeTokenAsync(id, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            return Problem(result.Error);
        }

        var wantsPng = Request.Headers.Accept
            .Any(value => value?.Contains("image/png", StringComparison.OrdinalIgnoreCase) == true);

        if (!wantsPng)
        {
            return Ok(new BarcodeResponse(id, result.Value));
        }

        // No caching headers on purpose. The payload is a bearer credential, and a QR sitting in
        // a shared proxy is an admission sitting in a shared proxy.
        return File(QrPng.Render(result.Value), "image/png");
    }

    /// <summary>Withdraws a ticket, with no money movement.</summary>
    /// <param name="id">The ticket id.</param>
    /// <param name="request">Why it is being withdrawn.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The voided ticket.</returns>
    /// <remarks>
    /// A reason code is required: a void with no reason is indistinguishable from a mistake, and
    /// the code is what makes "how many complimentary admissions did we withdraw" answerable.
    /// No money moves — spec section 11 pairs a void with a refund when it must, which keeps
    /// withdrawing an admission and returning its price as separate authorisations.
    ///
    /// Voiding returns the promo-code use the order consumed, per the maintainer's decision that
    /// a void means the sale never really happened while a refund means the buyer changed their
    /// mind. Units go back to the pool while the slot is still ahead.
    ///
    /// Requires an <c>Idempotency-Key</c>, so a retry after a lost response returns the original
    /// answer.
    /// </remarks>
    /// <response code="200">The ticket is void.</response>
    /// <response code="400">The Idempotency-Key header is missing or too long.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller may not perform after-sale actions.</response>
    /// <response code="404">No such ticket in the caller's organization.</response>
    /// <response code="409">Already redeemed, or no longer voidable.</response>
    /// <response code="422">No reason code was supplied.</response>
    [HttpPost("{id:guid}/void")]
    [Idempotent]
    [Authorize(Policy = Policies.AfterSale)]
    [ProducesResponseType(typeof(TicketResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TicketResponse>> Void(
        Guid id,
        [FromBody] VoidTicketRequest request,
        CancellationToken cancellationToken)
    {
        var result = await voids.VoidAsync(id, request, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}

/// <summary>A ticket's signed barcode payload.</summary>
/// <param name="TicketId">Which ticket it admits.</param>
/// <param name="Token">
/// The compact signed token to encode in a QR. Treat it as the credential it is.
/// </param>
public sealed record BarcodeResponse(Guid TicketId, string Token);
