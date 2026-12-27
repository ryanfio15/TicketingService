using Ticketing.Domain.Messaging;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Application.Webhooks;

/// <summary>
/// Persistence for webhook deliveries and the fan-out that creates them (spec section 8).
/// </summary>
/// <remarks>
/// Every method takes the tenant explicitly or works across tenants by design: the callers are
/// worker jobs with no ambient organization. ADR 0007, and the two later occasions this project
/// relearned it.
/// </remarks>
public interface IWebhookDeliveryRepository
{
    /// <summary>
    /// Outbox events that have not been fanned out yet, across every tenant.
    /// </summary>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Deliverable events awaiting fan-out, oldest first.</returns>
    Task<IReadOnlyList<OutboxMessage>> ListAwaitingFanOutAsync(
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Partners subscribed to events, limited to those an event concerns.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="audience">Which channels the event concerns.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Each active subscriber's id and endpoint.</returns>
    /// <remarks>
    /// A partner never hears about another partner's sales, or about direct ones.
    ///
    /// Suspended partners are excluded. A suspended reseller is one the organization has
    /// deliberately stopped dealing with, and continuing to post them order data would be both
    /// surprising and, for a terminated contract, wrong.
    /// </remarks>
    Task<IReadOnlyList<WebhookSubscriber>> ListSubscribersAsync(
        Guid organizationId,
        EventAudience audience,
        CancellationToken cancellationToken);

    /// <summary>Which of a batch's deliveries exist already.</summary>
    /// <param name="partnerIds">Subscribers in the batch.</param>
    /// <param name="outboxMessageIds">Events in the batch.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The partner and event of each one found.</returns>
    Task<IReadOnlySet<(Guid PartnerId, Guid OutboxMessageId)>> ListExistingAsync(
        IReadOnlyCollection<Guid> partnerIds,
        IReadOnlyCollection<Guid> outboxMessageIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Creates a batch of deliveries and records its events as fanned out, in one transaction.
    /// </summary>
    /// <param name="deliveries">One delivery per subscriber per event.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <remarks>
    /// The events are the ones <see cref="ListAwaitingFanOutAsync"/> returned, already marked. The
    /// unique index on partner and event still rejects a duplicate, which fails the whole batch;
    /// the next pass then finds it with <see cref="ListExistingAsync"/>.
    /// </remarks>
    Task SaveFanOutAsync(
        IReadOnlyCollection<WebhookDelivery> deliveries,
        CancellationToken cancellationToken);
    /// <summary>Deliveries that are due for an attempt, across every tenant.</summary>
    /// <param name="now">The current instant.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="partnerLimit">Maximum rows to return for any one partner.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Due deliveries, oldest attempt time first.</returns>
    Task<IReadOnlyList<WebhookDelivery>> ListDueAsync(
        DateTimeOffset now,
        int limit,
        int partnerLimit,
        CancellationToken cancellationToken);

    /// <summary>Saves the outcome of every attempt recorded since the last save.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task SaveAttemptsAsync(CancellationToken cancellationToken);

    /// <summary>Reads one delivery within a tenant.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="deliveryId">The delivery.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked delivery, or null.</returns>
    Task<WebhookDelivery?> GetAsync(
        Guid organizationId,
        Guid deliveryId,
        CancellationToken cancellationToken);

    /// <summary>Lists a partner's deliveries, newest first, for the admin API.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="partnerId">The subscriber.</param>
    /// <param name="status">Only this status, or null for all.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The deliveries.</returns>
    Task<IReadOnlyList<WebhookDelivery>> ListForPartnerAsync(
        Guid organizationId,
        Guid partnerId,
        WebhookDeliveryStatus? status,
        int limit,
        CancellationToken cancellationToken);
}

/// <summary>A partner subscribed to an organization's events.</summary>
/// <param name="PartnerId">The subscriber.</param>
/// <param name="Url">Where deliveries go.</param>
public sealed record WebhookSubscriber(Guid PartnerId, string Url);
