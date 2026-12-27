using Ticketing.Domain.Messaging;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Application.Webhooks;

/// <summary>
/// Turns outbox events into one delivery per subscriber (spec section 8).
/// </summary>
/// <remarks>
/// Deliveries come from the outbox through the worker, which is what keeps invariant 5 intact:
/// nothing calls a webhook inside a request, and an event exists to be delivered only because its
/// business change committed.
///
/// Fan-out and delivery are separate passes on purpose. One subscriber being slow must not delay
/// another's events, and a delivery that is owed should survive a crash between being decided and
/// being attempted — which it does, because the decision is a committed row.
/// </remarks>
/// <param name="deliveries">Delivery persistence and the subscriber lookup.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class WebhookFanOutService(
    IWebhookDeliveryRepository deliveries,
    TimeProvider timeProvider)
{
    /// <summary>Fans out one batch of events.</summary>
    /// <param name="batchSize">How many events to take.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the pass did.</returns>
    public async Task<WebhookFanOutBatch> FanOutAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        var events = await deliveries
            .ListAwaitingFanOutAsync(batchSize, cancellationToken)
            .ConfigureAwait(false);

        if (events.Count == 0)
        {
            return new WebhookFanOutBatch(0, 0, HasMore: false);
        }

        var now = timeProvider.GetUtcNow();

        // Subscribers are read once per audience rather than once per event: a busy batch is mostly
        // a few channels' sales, and the list changes far more slowly than events arrive.
        var subscribersByAudience =
            new Dictionary<(Guid, EventAudience), IReadOnlyList<WebhookSubscriber>>();
        var owed = new List<WebhookDelivery>();

        foreach (var message in events)
        {
            var key = (message.OrganizationId, message.Audience);

            if (!subscribersByAudience.TryGetValue(key, out var subscribers))
            {
                subscribers = await deliveries
                    .ListSubscribersAsync(message.OrganizationId, message.Audience, cancellationToken)
                    .ConfigureAwait(false);

                subscribersByAudience[key] = subscribers;
            }

            foreach (var subscriber in subscribers)
            {
                var delivery = WebhookDelivery.Create(
                    message.OrganizationId,
                    subscriber.PartnerId,
                    message.Id,
                    message.Type,
                    message.Payload,
                    subscriber.Url,
                    now);

                if (delivery.IsSuccess)
                {
                    owed.Add(delivery.Value);
                }
            }

            // Marked fanned out even when nobody is subscribed. The alternative leaves the event
            // rescanned on every pass forever, and "no subscribers" is a complete answer.
            message.MarkWebhooksFannedOut(now);
        }

        // Normally none. An event is fanned out twice only if somebody clears its mark by hand.
        var existing = await deliveries
            .ListExistingAsync(
                owed.Select(d => d.PartnerId).Distinct().ToList(),
                events.Select(e => e.Id).ToList(),
                cancellationToken)
            .ConfigureAwait(false);

        owed.RemoveAll(d => existing.Contains((d.PartnerId, d.OutboxMessageId)));

        await deliveries.SaveFanOutAsync(owed, cancellationToken).ConfigureAwait(false);

        return new WebhookFanOutBatch(events.Count, owed.Count, HasMore: events.Count >= batchSize);
    }
}

/// <summary>What one fan-out pass did.</summary>
/// <param name="EventsConsidered">Outbox events taken in this pass.</param>
/// <param name="DeliveriesCreated">Deliveries written across those events.</param>
/// <param name="HasMore">Whether more events are probably waiting.</param>
public sealed record WebhookFanOutBatch(int EventsConsidered, int DeliveriesCreated, bool HasMore);
