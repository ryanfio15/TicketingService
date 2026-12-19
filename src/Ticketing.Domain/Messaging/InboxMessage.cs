using Ticketing.Domain.Common;

namespace Ticketing.Domain.Messaging;

/// <summary>
/// A received provider event, recorded so the same delivery is never processed twice
/// (docs/design/phase1.md section 9).
/// </summary>
/// <remarks>
/// <para>
/// Payment providers guarantee at-least-once delivery, so a confirmation webhook will sometimes
/// arrive two or three times. Spec section 9 is explicit: "stores the event in an inbox table
/// (duplicates are ignored by event ID)". Processing one twice would convert holds twice and
/// issue two sets of tickets for one payment.
/// </para>
/// <para>
/// Deliberately keyed on the <em>provider's</em> event id rather than anything we generate. The
/// provider's id is the only thing that is stable across its retries.
/// </para>
/// <para>
/// There is no organization on this row, and that is not an oversight. A webhook arrives before
/// anything has been resolved — the provider authenticates with a signature, not a tenant token —
/// so the tenant is not known until the event's order is looked up. Scoping it would mean
/// deciding the tenant before the data says what it is.
/// </para>
/// </remarks>
public sealed class InboxMessage : Entity
{
    private InboxMessage(
        Guid id,
        string provider,
        string eventId,
        string eventType,
        string payload,
        DateTimeOffset receivedAt) : base(id)
    {
        Provider = provider;
        EventId = eventId;
        EventType = eventType;
        Payload = payload;
        ReceivedAt = receivedAt;
    }

    private InboxMessage()
    {
    }

    /// <summary>Which provider sent it, e.g. <c>stripe</c>.</summary>
    public string Provider { get; private set; } = string.Empty;

    /// <summary>The provider's own event identifier. Unique per provider.</summary>
    public string EventId { get; private set; } = string.Empty;

    /// <summary>The provider's event type, e.g. <c>payment_intent.succeeded</c>.</summary>
    public string EventType { get; private set; } = string.Empty;

    /// <summary>The raw body, kept for replay and for arguing with the provider.</summary>
    public string Payload { get; private set; } = string.Empty;

    /// <summary>When it arrived, in UTC.</summary>
    public DateTimeOffset ReceivedAt { get; private set; }

    /// <summary>When it was successfully handled, in UTC, if it has been.</summary>
    public DateTimeOffset? ProcessedAt { get; private set; }

    /// <summary>Why handling failed, if it did.</summary>
    public string? LastError { get; private set; }

    /// <summary>Whether this event has been handled.</summary>
    public bool IsProcessed => ProcessedAt is not null;

    /// <summary>Records a received event.</summary>
    /// <param name="provider">The provider's name.</param>
    /// <param name="eventId">The provider's event identifier.</param>
    /// <param name="eventType">The provider's event type.</param>
    /// <param name="payload">The raw body.</param>
    /// <param name="receivedAt">When it arrived.</param>
    /// <returns>The message, or a validation error.</returns>
    public static Result<InboxMessage> Receive(
        string? provider,
        string? eventId,
        string? eventType,
        string? payload,
        DateTimeOffset receivedAt)
    {
        if (string.IsNullOrWhiteSpace(provider)
            || string.IsNullOrWhiteSpace(eventId)
            || string.IsNullOrWhiteSpace(eventType))
        {
            return Result<InboxMessage>.Failure(InboxErrors.Incomplete);
        }

        return Result<InboxMessage>.Success(new InboxMessage(
            NewId(),
            provider.Trim(),
            eventId.Trim(),
            eventType.Trim(),
            payload ?? string.Empty,
            receivedAt.ToUniversalTime()));
    }

    /// <summary>Marks the event as handled.</summary>
    /// <param name="at">When handling finished.</param>
    /// <returns>Success. Idempotent.</returns>
    public Result MarkProcessed(DateTimeOffset at)
    {
        ProcessedAt = at.ToUniversalTime();
        LastError = null;

        return Result.Success();
    }

    /// <summary>Records that handling failed, so it can be retried.</summary>
    /// <param name="error">What went wrong.</param>
    /// <returns>Success.</returns>
    /// <remarks>
    /// The row stays unprocessed on purpose. Returning a non-2xx to the provider makes it retry,
    /// and the retry finds this row and tries the work again rather than treating the event as
    /// already seen.
    /// </remarks>
    public Result MarkFailed(string? error)
    {
        var trimmed = error?.Trim();
        LastError = string.IsNullOrEmpty(trimmed)
            ? null
            : trimmed[..Math.Min(trimmed.Length, 1000)];

        return Result.Success();
    }
}

/// <summary>Error codes raised by <see cref="InboxMessage"/>.</summary>
public static class InboxErrors
{
    /// <summary>A required field was missing.</summary>
    public static readonly Error Incomplete = new(
        "INBOX_MESSAGE_INCOMPLETE",
        "An inbox message requires a provider, an event id and an event type.");
}
