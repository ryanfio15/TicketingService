namespace Ticketing.Application.Webhooks;

/// <summary>What happened when a delivery was posted.</summary>
/// <param name="Accepted">Whether the subscriber accepted it.</param>
/// <param name="StatusCode">The HTTP status, or null when nothing was reached.</param>
/// <param name="Error">What went wrong, for the dead-letter list.</param>
public sealed record WebhookSendResult(bool Accepted, int? StatusCode, string? Error);

/// <summary>
/// Posts a signed delivery to a subscriber (spec section 8).
/// </summary>
/// <remarks>
/// A port so the worker's retry and dead-letter logic can be tested without a web server, and so
/// a test can make an endpoint fail on demand. It never throws for a transport fault: an
/// unreachable subscriber is an expected outcome that schedules a retry, not an exception the
/// job has to catch to stay alive.
/// </remarks>
public interface IWebhookSender
{
    /// <summary>Posts one delivery.</summary>
    /// <param name="url">The subscriber's endpoint.</param>
    /// <param name="eventId">The delivery id, sent as <c>X-Event-Id</c> for deduplication.</param>
    /// <param name="eventType">The event type, sent as <c>X-Event-Type</c>.</param>
    /// <param name="payload">The body, which is what gets signed.</param>
    /// <param name="secret">The subscriber's signing secret, already decrypted.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Whether it was accepted, and why not if it was not.</returns>
    Task<WebhookSendResult> SendAsync(
        string url,
        Guid eventId,
        string eventType,
        string payload,
        string secret,
        CancellationToken cancellationToken);
}
