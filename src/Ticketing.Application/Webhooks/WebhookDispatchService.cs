using Ticketing.Application.Abstractions;
using Ticketing.Application.Partners;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Application.Webhooks;

/// <summary>
/// Attempts due deliveries, retries the failures and dead-letters the hopeless
/// (spec section 8).
/// </summary>
/// <param name="deliveries">Delivery persistence.</param>
/// <param name="partners">Subscriber lookup, for the signing secret.</param>
/// <param name="secrets">Decryption for that secret.</param>
/// <param name="sender">Posts the signed body.</param>
/// <param name="metrics">Business metrics (spec section 13).</param>
/// <param name="timeProvider">The clock.</param>
public sealed class WebhookDispatchService(
    IWebhookDeliveryRepository deliveries,
    IPartnerRepository partners,
    ISecretProtector secrets,
    IWebhookSender sender,
    TicketingMetrics metrics,
    TimeProvider timeProvider)
{
    /// <summary>Attempts one batch of due deliveries.</summary>
    /// <param name="batchSize">How many to take.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the pass did.</returns>
    /// <remarks>
    /// Each delivery's outcome is saved on its own, rather than the batch being committed at the
    /// end. A crash part-way through a batch must not re-send everything that already succeeded:
    /// the subscriber would see duplicates for events it had already acknowledged, and the
    /// at-least-once contract is meant to be a floor rather than an excuse.
    /// </remarks>
    public async Task<WebhookDispatchBatch> DispatchAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        var due = await deliveries
            .ListDueAsync(now, batchSize, cancellationToken)
            .ConfigureAwait(false);

        var delivered = 0;
        var failed = 0;
        var deadLettered = 0;

        foreach (var delivery in due)
        {
            var secret = await ResolveSecretAsync(delivery, cancellationToken).ConfigureAwait(false);

            if (secret is null)
            {
                // The subscriber's webhook was removed, or its secret cannot be decrypted, while
                // this delivery was queued. Sending unsigned is not an option — the signature is
                // the only thing that makes a delivery trustworthy — so it fails and eventually
                // dead-letters, which is also what puts it in front of an admin.
                delivery.MarkFailed("No usable signing secret for this subscriber.", now);
            }
            else
            {
                var result = await sender
                    .SendAsync(
                        delivery.Url,
                        delivery.EventId,
                        delivery.EventType,
                        delivery.Payload,
                        secret,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (result.Accepted)
                {
                    delivery.MarkDelivered(now);
                }
                else
                {
                    delivery.MarkFailed(
                        result.Error ?? $"The subscriber answered {result.StatusCode}.",
                        now);
                }
            }

            await deliveries.SaveAttemptAsync(delivery, cancellationToken).ConfigureAwait(false);

            switch (delivery.Status)
            {
                case WebhookDeliveryStatus.Delivered:
                    delivered++;
                    metrics.WebhookDelivery("delivered");

                    break;

                case WebhookDeliveryStatus.DeadLettered:
                    deadLettered++;
                    metrics.WebhookDelivery("dead_lettered");

                    break;

                default:
                    failed++;
                    metrics.WebhookDelivery("retrying");

                    break;
            }
        }

        return new WebhookDispatchBatch(due.Count, delivered, failed, deadLettered);
    }

    private async Task<string?> ResolveSecretAsync(
        WebhookDelivery delivery,
        CancellationToken cancellationToken)
    {
        var subscription = await partners
            .FindWebhookAsync(delivery.OrganizationId, delivery.PartnerId, cancellationToken)
            .ConfigureAwait(false);

        if (subscription is null)
        {
            return null;
        }

        try
        {
            return secrets.Unprotect(subscription.SecretCiphertext);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Encrypted under a master key this host does not have, or altered in the database.
            // Either way there is nothing to sign with, and guessing is not available.
            return null;
        }
    }
}

/// <summary>What one dispatch pass did.</summary>
/// <param name="Attempted">Deliveries taken in this pass.</param>
/// <param name="Delivered">Accepted by their subscriber.</param>
/// <param name="Failed">Refused or unreachable, and scheduled for another attempt.</param>
/// <param name="DeadLettered">Past the retry window and now awaiting an admin.</param>
public sealed record WebhookDispatchBatch(
    int Attempted,
    int Delivered,
    int Failed,
    int DeadLettered);
