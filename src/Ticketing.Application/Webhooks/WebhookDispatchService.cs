using System.Threading.Channels;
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
    /// <param name="limits">How many to take, and how many to send at once.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the pass did.</returns>
    /// <remarks>
    /// Requests run in parallel; everything that touches the database happens on this method's own
    /// flow, because the context serves one caller at a time.
    ///
    /// Outcomes are saved as they arrive rather than at the end. A crash part-way through must not
    /// re-send everything that already succeeded.
    /// </remarks>
    public async Task<WebhookDispatchBatch> DispatchAsync(
        WebhookDispatchLimits limits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);

        var due = await deliveries
            .ListDueAsync(
                timeProvider.GetUtcNow(),
                limits.BatchSize,
                limits.PartnerBatchSize,
                cancellationToken)
            .ConfigureAwait(false);

        var queues = new List<PartnerQueue>();

        foreach (var partner in due.GroupBy(d => (d.OrganizationId, d.PartnerId)))
        {
            var secret = await ResolveSecretAsync(
                partner.Key.OrganizationId, partner.Key.PartnerId, cancellationToken)
                .ConfigureAwait(false);

            queues.Add(new PartnerQueue([.. partner], secret));
        }

        var outcomes = Channel.CreateUnbounded<Outcome>(
            new UnboundedChannelOptions { SingleReader = true });

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(limits.Concurrency);

        var sending = SendAllAsync(queues, limits, slots, outcomes.Writer, stopping.Token);
        WebhookDispatchBatch recorded;

        try
        {
            recorded = await RecordAsync(outcomes.Reader).ConfigureAwait(false);
        }
        finally
        {
            // Only does anything when recording failed. The requests still out must finish before
            // the scope they are using goes away.
            await stopping.CancelAsync().ConfigureAwait(false);
            await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await sending.ConfigureAwait(false);

        var full = due.Count >= limits.BatchSize
            || queues.Exists(queue => queue.Deliveries.Count >= limits.PartnerBatchSize);

        // Without progress there is no point in going straight round again.
        return recorded with { HasMore = full && recorded.Delivered > 0 };
    }

    private async Task SendAllAsync(
        List<PartnerQueue> queues,
        WebhookDispatchLimits limits,
        SemaphoreSlim slots,
        ChannelWriter<Outcome> outcomes,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task
                .WhenAll(queues.Select(queue =>
                    SendQueueAsync(queue, limits, slots, outcomes, cancellationToken)))
                .ConfigureAwait(false);
        }
        finally
        {
            outcomes.Complete();
        }
    }

    private async Task SendQueueAsync(
        PartnerQueue queue,
        WebhookDispatchLimits limits,
        SemaphoreSlim slots,
        ChannelWriter<Outcome> outcomes,
        CancellationToken cancellationToken)
    {
        if (queue.Secret is not { } secret)
        {
            // The subscriber's webhook was removed, or its secret cannot be decrypted, while these
            // were queued. Sending unsigned is not an option — the signature is the only thing that
            // makes a delivery trustworthy — so they fail and eventually dead-letter, which is also
            // what puts them in front of an admin.
            foreach (var delivery in queue.Deliveries)
            {
                outcomes.TryWrite(new Outcome(
                    delivery,
                    new WebhookSendResult(
                        false, null, "No usable signing secret for this subscriber.")));
            }

            return;
        }

        var unreachable = false;

        await Parallel.ForEachAsync(
            queue.Deliveries,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = limits.PartnerConcurrency,
                CancellationToken = cancellationToken,
            },
            async (delivery, token) =>
            {
                await slots.WaitAsync(token).ConfigureAwait(false);

                try
                {
                    // An endpoint that does not answer costs a full timeout every time. The rest of
                    // its queue stays due for the next pass, without using up an attempt.
                    if (Volatile.Read(ref unreachable))
                    {
                        return;
                    }

                    var result = await sender
                        .SendAsync(
                            delivery.Url,
                            delivery.EventId,
                            delivery.EventType,
                            delivery.Payload,
                            secret,
                            token)
                        .ConfigureAwait(false);

                    if (!result.Accepted && result.StatusCode is null)
                    {
                        Volatile.Write(ref unreachable, true);
                    }

                    outcomes.TryWrite(new Outcome(delivery, result));
                }
                finally
                {
                    slots.Release();
                }
            }).ConfigureAwait(false);
    }

    private async Task<WebhookDispatchBatch> RecordAsync(ChannelReader<Outcome> outcomes)
    {
        var (delivered, failed, deadLettered) = (0, 0, 0);

        // Not cancellable: during a shutdown, what subscribers have already accepted still has to be
        // written down or they get it twice. The senders stop at once, which ends this loop.
        while (await outcomes.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            var finished = new List<WebhookDelivery>();

            // Everything that came in during the last save goes into one statement.
            while (outcomes.TryRead(out var outcome))
            {
                Apply(outcome);
                finished.Add(outcome.Delivery);
            }

            await deliveries.SaveAttemptsAsync(CancellationToken.None).ConfigureAwait(false);

            foreach (var delivery in finished)
            {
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
        }

        return new WebhookDispatchBatch(
            delivered + failed + deadLettered, delivered, failed, deadLettered, HasMore: false);
    }

    private void Apply(Outcome outcome)
    {
        var now = timeProvider.GetUtcNow();

        if (outcome.Result.Accepted)
        {
            outcome.Delivery.MarkDelivered(now);
        }
        else
        {
            outcome.Delivery.MarkFailed(
                outcome.Result.Error ?? $"The subscriber answered {outcome.Result.StatusCode}.",
                now);
        }
    }
    private async Task<string?> ResolveSecretAsync(
        Guid organizationId,
        Guid partnerId,
        CancellationToken cancellationToken)
    {
        var subscription = await partners
            .FindWebhookAsync(organizationId, partnerId, cancellationToken)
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

    private sealed record PartnerQueue(IReadOnlyList<WebhookDelivery> Deliveries, string? Secret);

    private sealed record Outcome(WebhookDelivery Delivery, WebhookSendResult Result);
}

/// <summary>What one dispatch pass did.</summary>
/// <param name="Attempted">Deliveries attempted in this pass.</param>
/// <param name="Delivered">Accepted by their subscriber.</param>
/// <param name="Failed">Refused or unreachable, and scheduled for another attempt.</param>
/// <param name="DeadLettered">Past the retry window and now awaiting an admin.</param>
/// <param name="HasMore">Whether more deliveries are probably due already.</param>
public sealed record WebhookDispatchBatch(
    int Attempted,
    int Delivered,
    int Failed,
    int DeadLettered,
    bool HasMore);
