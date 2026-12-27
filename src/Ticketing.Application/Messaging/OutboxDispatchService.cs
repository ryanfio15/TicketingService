using Ticketing.Domain.Messaging;

namespace Ticketing.Application.Messaging;

/// <summary>Moves queued events from the outbox to the broker (CLAUDE.md invariant 5).</summary>
/// <param name="reader">Reads and marks outbox rows.</param>
/// <param name="publisher">Publishes to the broker.</param>
/// <remarks>
/// An attempt is counted only when the broker refused the event itself. Counting outages as well
/// once meant that a broker down for a minute used up the attempts of healthy events, which were
/// then skipped for good (ADR 0013).
///
/// The results of a batch are saved together, because a save per event could not keep up with a busy
/// sale. If the worker crashes before that save, the whole batch is sent again, which consumers must
/// expect anyway.
/// </remarks>
public sealed class OutboxDispatchService(IOutboxReader reader, IEventPublisher publisher)
{
    /// <summary>Publishes one batch, oldest first.</summary>
    /// <param name="batchSize">Most events to publish.</param>
    /// <param name="maxAttempts">Events refused this many times are skipped.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the batch did.</returns>
    public async Task<OutboxDispatchBatch> DispatchAsync(
        int batchSize,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var pending = await reader
            .ListPendingAsync(batchSize, maxAttempts, cancellationToken)
            .ConfigureAwait(false);

        var dispatched = 0;
        var rejected = 0;
        string? unavailable = null;

        try
        {
            foreach (var message in pending)
            {
                var result = await publisher
                    .PublishAsync(message, cancellationToken)
                    .ConfigureAwait(false);

                if (result.Outcome == PublishOutcome.Accepted)
                {
                    reader.MarkDispatched(message);
                    dispatched++;
                }
                else if (result.Outcome == PublishOutcome.Rejected)
                {
                    reader.MarkFailed(message, Shorten(result.Error));
                    rejected++;
                }
                else
                {
                    // The rest of the batch would fail the same way. The row is left untouched.
                    unavailable = result.Error ?? "The broker is unavailable.";

                    break;
                }
            }
        }
        finally
        {
            // Also when a shutdown stops the batch part way, and not cancellable: these events are
            // already out, and skipping this write would send them a second time.
            if (dispatched + rejected > 0)
            {
                await reader.SaveAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        // A refused event is still pending, so fetching again at once would spend its remaining
        // attempts in moments. It waits for the next pass instead.
        return new OutboxDispatchBatch(
            dispatched,
            rejected,
            HasMore: unavailable is null && pending.Count == batchSize && rejected == 0,
            unavailable);
    }

    private static string? Shorten(string? error) =>
        error?.Length > OutboxMessage.MaxErrorLength ? error[..OutboxMessage.MaxErrorLength] : error;
}
