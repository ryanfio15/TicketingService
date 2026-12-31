using Ticketing.Domain.Webhooks;

namespace Ticketing.Contracts;

/// <summary>A webhook delivery as returned by the admin API.</summary>
/// <param name="Id">Identity, and the <c>X-Event-Id</c> the subscriber deduplicates on.</param>
/// <param name="EventType">What happened.</param>
/// <param name="Status">Where it is in its retry life.</param>
/// <param name="AttemptCount">How many attempts have been made.</param>
/// <param name="Url">Where it is addressed.</param>
/// <param name="CreatedAt">When it was created, or last replayed.</param>
/// <param name="NextAttemptAt">When the next attempt is due, or null if it is finished.</param>
/// <param name="DeliveredAt">When the subscriber accepted it, or null.</param>
/// <param name="LastError">Why the last attempt failed, if it did.</param>
/// <remarks>
/// Deliberately without the payload. A dead-letter list is read to find out what failed and why,
/// and including every body would make the common case — "show me this partner's failures" — both
/// slow and a way to read order data through an operational endpoint.
/// </remarks>
public sealed record WebhookDeliveryResponse(
    Guid Id,
    string EventType,
    WebhookDeliveryStatus Status,
    int AttemptCount,
    string Url,
    DateTimeOffset CreatedAt,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? DeliveredAt,
    string? LastError);
