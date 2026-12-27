using Ticketing.Domain.Common;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Domain.Messaging;

/// <summary>
/// An event waiting to be published. Written in the same transaction as the business change
/// it describes, so an event exists if and only if that change committed
/// (CLAUDE.md invariant 5). The worker dispatches it to RabbitMQ; nothing publishes from
/// inside a request.
/// </summary>
public sealed class OutboxMessage : Entity
{
    /// <summary>Longest <see cref="LastError"/> that can be stored.</summary>
    public const int MaxErrorLength = 2_000;

    private OutboxMessage(
        Guid id,
        Guid organizationId,
        string type,
        string payload,
        DateTimeOffset occurredAt,
        EventAudience audience) : base(id)
    {
        OrganizationId = organizationId;
        ChannelId = audience.ChannelId;
        SlotId = audience.SlotId;
        Type = type;
        Payload = payload;
        OccurredAt = occurredAt;

        // Never sent to subscribers, so it must not wait for them: rows that wait forever make every
        // fan-out pass slower.
        WebhooksFannedOutAt = WebhookEventTypes.IsDeliverable(type) ? null : occurredAt;
    }

    private OutboxMessage()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>Event type, e.g. <c>order.confirmed</c>.</summary>
    public string Type { get; private set; } = string.Empty;

    /// <summary>Serialised event body.</summary>
    public string Payload { get; private set; } = string.Empty;

    /// <summary>The channel whose partner may receive this event, or null.</summary>
    public Guid? ChannelId { get; private set; }

    /// <summary>The slot whose sellers may all receive this event, or null.</summary>
    public Guid? SlotId { get; private set; }

    /// <summary>Which partners this event concerns.</summary>
    public EventAudience Audience => new(ChannelId, SlotId);

    /// <summary>When the business change happened, in UTC.</summary>
    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>When the worker successfully published it, or null while pending.</summary>
    public DateTimeOffset? DispatchedAt { get; private set; }

    /// <summary>
    /// How many times the broker has answered for this message. Attempts during an outage are not
    /// counted, because they say nothing about the message.
    /// </summary>
    public int AttemptCount { get; private set; }

    /// <summary>Why the last attempt failed, if it did.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// When this event was fanned out to webhook subscribers, or null if it is waiting to be. An event
    /// type subscribers do not receive never waits, so it is set when the event is queued.
    /// </summary>
    /// <remarks>
    /// A watermark, not the correctness guarantee. It exists only so the fan-out job can scan a
    /// bounded set of rows instead of every event ever written; what actually makes a repeated
    /// fan-out harmless is the unique index on <c>(PartnerId, OutboxMessageId)</c>, which rejects
    /// the duplicate at the database exactly as the inbox does for provider events. Separating
    /// the two matters: if this column were the guard, a crash between the inserts and the
    /// update would send every subscriber a second copy.
    ///
    /// Distinct from <see cref="DispatchedAt"/>, which is about the broker. An event goes to both
    /// and either can be behind.
    /// </remarks>
    public DateTimeOffset? WebhooksFannedOutAt { get; private set; }

    /// <summary>Records that subscribers' deliveries have been created for this event.</summary>
    /// <param name="at">When the fan-out committed.</param>
    /// <returns>Success. Idempotent, because the unique index is the real guard.</returns>
    public Result MarkWebhooksFannedOut(DateTimeOffset at)
    {
        WebhooksFannedOutAt = at.ToUniversalTime();

        return Result.Success();
    }

    /// <summary>Queues an event for publication.</summary>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="type">Event type.</param>
    /// <param name="payload">Serialised body.</param>
    /// <param name="occurredAt">When the change happened. Supplied by TimeProvider.</param>
    /// <param name="audience">Which partners it concerns. The default is none.</param>
    /// <returns>The message, or a validation error.</returns>
    public static Result<OutboxMessage> Queue(
        Guid organizationId,
        string? type,
        string? payload,
        DateTimeOffset occurredAt,
        EventAudience audience = default)
    {
        if (organizationId == Guid.Empty
            || string.IsNullOrWhiteSpace(type)
            || string.IsNullOrWhiteSpace(payload))
        {
            return Result<OutboxMessage>.Failure(OutboxErrors.Incomplete);
        }

        return Result<OutboxMessage>.Success(new OutboxMessage(
            NewId(),
            organizationId,
            type.Trim(),
            payload,
            occurredAt.ToUniversalTime(),
            audience));
    }

    /// <summary>
    /// Marks the message published. Dispatching an already-dispatched message is a bug in the
    /// worker's leasing, so it is rejected rather than silently ignored.
    /// </summary>
    /// <param name="at">When it was published.</param>
    /// <returns>Success, or <see cref="OutboxErrors.AlreadyDispatched"/>.</returns>
    public Result MarkDispatched(DateTimeOffset at)
    {
        if (DispatchedAt is not null)
        {
            return Result.Failure(OutboxErrors.AlreadyDispatched);
        }

        DispatchedAt = at.ToUniversalTime();
        AttemptCount++;
        LastError = null;
        return Result.Success();
    }

    /// <summary>Records that the broker refused this message.</summary>
    /// <param name="error">Why it failed.</param>
    /// <returns>Success, or <see cref="OutboxErrors.AlreadyDispatched"/>.</returns>
    public Result MarkFailed(string? error)
    {
        if (DispatchedAt is not null)
        {
            return Result.Failure(OutboxErrors.AlreadyDispatched);
        }

        AttemptCount++;
        LastError = error;
        return Result.Success();
    }
}

/// <summary>Error codes raised by <see cref="OutboxMessage"/>.</summary>
public static class OutboxErrors
{
    /// <summary>A required field was missing.</summary>
    public static readonly Error Incomplete = new(
        "OUTBOX_MESSAGE_INCOMPLETE",
        "An outbox message requires an organization, type and payload.");

    /// <summary>The message had already been published.</summary>
    public static readonly Error AlreadyDispatched = new(
        "OUTBOX_MESSAGE_ALREADY_DISPATCHED",
        "This outbox message has already been dispatched.");
}
