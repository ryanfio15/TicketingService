using Ticketing.Domain.Common;

namespace Ticketing.Domain.Webhooks;

/// <summary>Where a delivery is in its retry life (spec section 8).</summary>
public enum WebhookDeliveryStatus
{
    /// <summary>Waiting for its next attempt.</summary>
    Pending = 1,

    /// <summary>The subscriber accepted it.</summary>
    Delivered = 2,

    /// <summary>
    /// Gave up after the retry window. Sits in the dead-letter list for an admin to inspect
    /// and replay.
    /// </summary>
    DeadLettered = 3,
}

/// <summary>
/// One event owed to one subscriber (spec section 8).
/// </summary>
/// <remarks>
/// A row per subscriber per event, rather than one row per event with a list of recipients: each
/// subscriber retries on its own schedule, and one slow endpoint must not hold up everybody
/// else's deliveries. The <c>(PartnerId, OutboxMessageId)</c> unique index is what makes the
/// fan-out idempotent — a second pass over the same outbox row is rejected by the database rather
/// than prevented by a check, the same arrangement the inbox uses for provider events
/// (invariant 5).
/// </remarks>
public sealed class WebhookDelivery : Entity
{
    /// <summary>How long a delivery is retried before it is dead-lettered.</summary>
    /// <remarks>Spec section 8: "retry with exponential backoff for up to 24 hours".</remarks>
    public const int RetryWindowHours = 24;

    private WebhookDelivery(
        Guid id,
        Guid organizationId,
        Guid partnerId,
        Guid outboxMessageId,
        string eventType,
        string payload,
        string url,
        DateTimeOffset now) : base(id)
    {
        OrganizationId = organizationId;
        PartnerId = partnerId;
        OutboxMessageId = outboxMessageId;
        EventType = eventType;
        Payload = payload;
        Url = url;
        CreatedAt = now;
        NextAttemptAt = now;
        Status = WebhookDeliveryStatus.Pending;
    }

    private WebhookDelivery()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The subscriber this delivery is owed to.</summary>
    public Guid PartnerId { get; private set; }

    /// <summary>The outbox row this was fanned out from.</summary>
    public Guid OutboxMessageId { get; private set; }

    /// <summary>
    /// The id the subscriber deduplicates on, sent as <c>X-Event-Id</c>.
    /// </summary>
    /// <remarks>
    /// The delivery's own id rather than the outbox message's. Spec section 8 says each delivery
    /// has a unique event id and receivers deduplicate on it; two subscribers of the same event
    /// are two deliveries, and giving them one id would mean a receiver that saw both could not
    /// tell a retry from a different recipient's copy. A retry of *this* delivery keeps this id,
    /// which is exactly what makes deduplication work.
    /// </remarks>
    public Guid EventId => Id;

    /// <summary>Event type, e.g. <c>order.confirmed</c>.</summary>
    public string EventType { get; private set; } = string.Empty;

    /// <summary>The body to deliver, exactly as it will be signed.</summary>
    public string Payload { get; private set; } = string.Empty;

    /// <summary>
    /// Where to deliver it, captured when the delivery was created.
    /// </summary>
    /// <remarks>
    /// Frozen rather than read from the partner at send time, and for the same class of reason
    /// prices freeze onto an order line (invariant 4): a delivery that has been retrying for
    /// hours should go where it was addressed. If an admin repoints the webhook, new events go to
    /// the new endpoint and in-flight ones are not silently redirected. A replay deliberately
    /// re-reads the current URL, because that is the point of replaying.
    /// </remarks>
    public string Url { get; private set; } = string.Empty;

    /// <summary>Where this delivery is in its retry life.</summary>
    public WebhookDeliveryStatus Status { get; private set; }

    /// <summary>How many attempts have been made.</summary>
    public int AttemptCount { get; private set; }

    /// <summary>When the next attempt is due. Null once it is finished.</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    /// <summary>When the subscriber accepted it, or null.</summary>
    public DateTimeOffset? DeliveredAt { get; private set; }

    /// <summary>Why the last attempt failed, if it did.</summary>
    public string? LastError { get; private set; }

    /// <summary>When the delivery was created.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Creates a delivery, due immediately.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="partnerId">The subscriber. Must not be empty.</param>
    /// <param name="outboxMessageId">The outbox row this came from. Must not be empty.</param>
    /// <param name="eventType">Event type. Required.</param>
    /// <param name="payload">The body to deliver. Required.</param>
    /// <param name="url">Where to deliver it. Required.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>The delivery, or a validation error.</returns>
    public static Result<WebhookDelivery> Create(
        Guid organizationId,
        Guid partnerId,
        Guid outboxMessageId,
        string? eventType,
        string? payload,
        string? url,
        DateTimeOffset now)
    {
        if (organizationId == Guid.Empty
            || partnerId == Guid.Empty
            || outboxMessageId == Guid.Empty
            || string.IsNullOrWhiteSpace(eventType)
            || string.IsNullOrWhiteSpace(payload)
            || string.IsNullOrWhiteSpace(url))
        {
            return Result<WebhookDelivery>.Failure(WebhookErrors.Incomplete);
        }

        return Result<WebhookDelivery>.Success(new WebhookDelivery(
            NewId(),
            organizationId,
            partnerId,
            outboxMessageId,
            eventType,
            payload,
            url,
            now));
    }

    /// <summary>Records that the subscriber accepted the delivery.</summary>
    /// <param name="now">The current instant.</param>
    /// <returns>Success.</returns>
    public Result MarkDelivered(DateTimeOffset now)
    {
        Status = WebhookDeliveryStatus.Delivered;
        AttemptCount++;
        DeliveredAt = now;
        NextAttemptAt = null;
        LastError = null;

        return Result.Success();
    }

    /// <summary>
    /// Records a failed attempt and schedules the next one, or gives up.
    /// </summary>
    /// <param name="error">What went wrong. Truncated for storage.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>Success.</returns>
    /// <remarks>
    /// Backoff doubles from one minute and is capped at an hour, so the 24-hour window holds
    /// roughly thirty attempts rather than thousands. The window is measured from
    /// <see cref="CreatedAt"/> rather than counted in attempts: a subscriber that was down all
    /// night and a subscriber that refused thirty times in a minute are different situations, and
    /// only elapsed time distinguishes them.
    /// </remarks>
    public Result MarkFailed(string? error, DateTimeOffset now)
    {
        AttemptCount++;
        LastError = Truncate(error);

        if (now - CreatedAt >= TimeSpan.FromHours(RetryWindowHours))
        {
            Status = WebhookDeliveryStatus.DeadLettered;
            NextAttemptAt = null;

            return Result.Success();
        }

        var backoff = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Min(AttemptCount, 6))));

        Status = WebhookDeliveryStatus.Pending;
        NextAttemptAt = now.Add(backoff);

        return Result.Success();
    }

    /// <summary>Puts a dead-lettered delivery back in the queue (spec section 8).</summary>
    /// <param name="url">The subscriber's current endpoint.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>Success, or <see cref="WebhookErrors.NotReplayable"/>.</returns>
    /// <remarks>
    /// Only a dead-lettered delivery can be replayed. Replaying a delivered one would send a
    /// duplicate nobody asked for, and replaying a pending one would race the job already
    /// working on it. The retry window restarts from now, because an admin replaying it has
    /// presumably just fixed whatever was wrong.
    /// </remarks>
    public Result Replay(string? url, DateTimeOffset now)
    {
        if (Status != WebhookDeliveryStatus.DeadLettered)
        {
            return Result.Failure(WebhookErrors.NotReplayable);
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            return Result.Failure(WebhookErrors.Incomplete);
        }

        Url = url;
        Status = WebhookDeliveryStatus.Pending;
        NextAttemptAt = now;
        CreatedAt = now;
        LastError = null;

        return Result.Success();
    }

    /// <summary>Whether this delivery is due for an attempt.</summary>
    /// <param name="now">The current instant.</param>
    /// <returns>True when it is pending and its next attempt time has arrived.</returns>
    public bool IsDue(DateTimeOffset now) =>
        Status == WebhookDeliveryStatus.Pending && NextAttemptAt <= now;

    private static string? Truncate(string? error) =>
        error is { Length: > 1000 } ? error[..1000] : error;
}

/// <summary>Error codes raised by <see cref="WebhookDelivery"/>.</summary>
public static class WebhookErrors
{
    /// <summary>A delivery was missing something it cannot be created without.</summary>
    public static readonly Error Incomplete = new(
        "WEBHOOK_DELIVERY_INCOMPLETE",
        "A webhook delivery needs a tenant, a subscriber, an event and a destination.");

    /// <summary>No delivery with that id exists in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "WEBHOOK_DELIVERY_NOT_FOUND",
        "No webhook delivery with that id exists.");

    /// <summary>Only a dead-lettered delivery can be replayed.</summary>
    public static readonly Error NotReplayable = new(
        "WEBHOOK_DELIVERY_NOT_REPLAYABLE",
        "Only a dead-lettered delivery can be replayed.");
}
