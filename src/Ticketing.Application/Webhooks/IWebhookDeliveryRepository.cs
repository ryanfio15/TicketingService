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

    /// <summary>
    /// Creates deliveries and marks the event fanned out, in one transaction.
    /// </summary>
    /// <param name="message">The event being fanned out.</param>
    /// <param name="deliveries">One delivery per subscriber.</param>
    /// <param name="now">The current instant, from the caller's clock.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many deliveries were actually created.</returns>
    /// <remarks>
    /// Duplicates are absorbed rather than reported: a second pass over the same event hits the
    /// unique index and that is the design working, not a fault to surface.
    /// </remarks>
    Task<int> AddFanOutAsync(
        OutboxMessage message,
        IReadOnlyCollection<WebhookDelivery> deliveries,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>Deliveries that are due for an attempt, across every tenant.</summary>
    /// <param name="now">The current instant.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Due deliveries, oldest attempt time first.</returns>
    Task<IReadOnlyList<WebhookDelivery>> ListDueAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Saves the outcome of an attempt.</summary>
    /// <param name="delivery">The delivery, already updated.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task SaveAttemptAsync(WebhookDelivery delivery, CancellationToken cancellationToken);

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
