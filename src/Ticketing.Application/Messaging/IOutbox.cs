using Ticketing.Domain.Messaging;

namespace Ticketing.Application.Messaging;

/// <summary>
/// Queues an event for publication, in the same transaction as the change it describes
/// (CLAUDE.md invariant 5, docs/design/phase1.md section 9).
/// </summary>
/// <remarks>
/// <para>
/// <strong>Nothing publishes to RabbitMQ or calls a webhook inside a request.</strong> The event
/// is written as a row by the same <c>SaveChanges</c> that writes the change, so the two cannot
/// come apart: there is no state where an order confirmed but its <c>order.confirmed</c> event was
/// lost, and none where the event went out for a confirmation that rolled back.
/// </para>
/// <para>
/// This method does not write anything by itself — it stages a row. The caller's unit of work is
/// what commits it, which is precisely the point.
/// </para>
/// </remarks>
public interface IOutbox
{
    /// <summary>Stages an event for the worker to publish.</summary>
    /// <param name="organizationId">
    /// The organization the event belongs to. Explicit because the provider webhook and the worker
    /// have no tenant of their own (ADR 0007); take it from the record that changed.
    /// </param>
    /// <param name="type">The event type, e.g. <c>order.confirmed</c>.</param>
    /// <param name="payload">The event body, as JSON.</param>
    /// <param name="audience">
    /// Which partners may receive it. Required, so that nobody can add an event without deciding.
    /// </param>
    void Queue(Guid organizationId, string type, string payload, EventAudience audience);
}
/// <summary>Reads and marks outbox messages, for the dispatcher.</summary>
public interface IOutboxReader
{
    /// <summary>Loads undispatched messages, oldest first, across all tenants.</summary>
    /// <param name="batchSize">Most messages to return.</param>
    /// <param name="maxAttempts">Messages refused this many times are skipped.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Messages awaiting publication.</returns>
    /// <remarks>
    /// Cross-tenant, because the dispatcher is the worker's job and has no tenant. Messages past
    /// the attempt limit are left in place rather than deleted: a message nobody can publish is
    /// evidence, and silently dropping it would lose the only record that a partner was never
    /// told something.
    /// </remarks>
    Task<IReadOnlyList<OutboxMessage>> ListPendingAsync(
        int batchSize,
        int maxAttempts,
        CancellationToken cancellationToken);

    /// <summary>Marks a message published. Nothing is stored until <see cref="SaveAsync"/>.</summary>
    /// <param name="message">The dispatched message.</param>
    void MarkDispatched(OutboxMessage message);

    /// <summary>
    /// Marks a message refused by the broker, so it is retried a limited number of times. Nothing is
    /// stored until <see cref="SaveAsync"/>.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="error">What went wrong.</param>
    void MarkFailed(OutboxMessage message, string? error);

    /// <summary>Stores every mark made since the last save, in one transaction.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task SaveAsync(CancellationToken cancellationToken);
}

/// <summary>Publishes an event to the message broker.</summary>
/// <remarks>
/// Called only by the worker's dispatcher, never from a request. The separation is invariant 5:
/// a broker that is down must not fail a sale, and an event must not go out for a transaction
/// that rolled back.
/// </remarks>
public interface IEventPublisher
{
    /// <summary>Publishes one event and waits for the broker to confirm it.</summary>
    /// <param name="message">
    /// The event. Its type is the routing key and its id is sent with it, so that a consumer can
    /// recognise a second copy.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Whether the broker took it, and if not, whether the event or the broker is at fault.</returns>
    Task<PublishResult> PublishAsync(OutboxMessage message, CancellationToken cancellationToken);
}
