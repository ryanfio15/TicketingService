using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Payments;
using Ticketing.Domain.Payments;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Receives payment provider webhooks (spec sections 4 and 9).
/// </summary>
/// <param name="webhooks">Webhook handling.</param>
/// <remarks>
/// <para>
/// <strong>Anonymous, and authenticated by signature instead.</strong> The caller is a payment
/// provider, which has no token and cannot get one. <c>VerifyAndParseWebhook</c> is therefore the
/// only thing standing between this endpoint and anyone who learns its address — an unverified
/// event would let a stranger confirm their own order for free.
/// </para>
/// <para>
/// Duplicates are expected. Providers deliver at least once, and the inbox's unique index on the
/// provider's event id turns a redelivery into a no-op rather than a second confirmation with a
/// second set of tickets.
/// </para>
/// </remarks>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/webhooks/payments/{provider}")]
[DataOn(DataSource.Service)]
[AllowAnonymous]
// Deliberately exempt from the anonymous per-IP limit. A provider delivers from a small pool of
// addresses and can burst well past 60/min after an outage, so that limit would start refusing
// payment events: they would be retried, but a 429 is indistinguishable to the provider from us
// being broken, and the backlog would grow faster than it drained. The endpoint is already
// protected by HMAC signature verification and by the inbox's unique index, which are stronger
// guarantees than a rate limit anyway. Volumetric defence belongs at the reverse proxy
// (spec section 5).
[DisableRateLimiting]
public sealed class PaymentWebhooksController(
    PaymentWebhookService webhooks) : TicketingControllerBase
{
    /// <summary>Accepts a provider event.</summary>
    /// <param name="provider">The provider sending it, from the route.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>No content on success.</returns>
    /// <remarks>
    /// The body is read as raw text, never model-bound. Providers sign the exact bytes, so
    /// anything that re-serialises the payload — including a round trip through a JSON binder —
    /// invalidates the signature.
    ///
    /// The status code is the retry instruction. `200` means handled or already seen, and stops
    /// the provider retrying. `500` means a transient failure and asks it to try again. `400`
    /// means the signature did not verify, which is never worth retrying.
    /// </remarks>
    /// <response code="200">The event was applied, or had already been applied.</response>
    /// <response code="400">The signature did not verify.</response>
    /// <response code="500">A transient failure. The provider should retry.</response>
    [HttpPost]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult> Receive(string provider, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(Request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        var headers = Request.Headers.ToDictionary(
            header => header.Key,
            header => header.Value.ToString(),
            StringComparer.OrdinalIgnoreCase);

        var result = await webhooks
            .HandleAsync(body, headers, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsSuccess)
        {
            return Ok();
        }

        // A bad signature is final; anything else is worth the provider retrying, so it has to
        // come back as a 5xx rather than as a 4xx the provider would give up on.
        return result.Error == PaymentErrors.WebhookSignatureInvalid
            ? Problem(result.Error)
            : StatusCode(StatusCodes.Status500InternalServerError, ProblemFor(result.Error));
    }

    private ProblemDetails ProblemFor(Domain.Common.Error error) =>
        Errors.ProblemDetailsBuilder.Build(
            StatusCodes.Status500InternalServerError,
            "Webhook could not be applied",
            error.Message,
            error.Code,
            HttpContext);
}
