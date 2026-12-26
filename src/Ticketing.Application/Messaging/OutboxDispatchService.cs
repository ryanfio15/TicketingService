using Ticketing.Domain.Messaging;

namespace Ticketing.Application.Messaging;

/// <summary>Moves queued events from the outbox to the broker (CLAUDE.md invariant 5).</summary>
/// <param name="reader">Reads and marks outbox rows.</param>
/// <param name="publisher">Publishes to the broker.</param>
/// <remarks>
/// An attempt is counted only when the broker refused the event itself. Counting outages as well
/// once meant that a broker down for a minute used up the attempts of healthy events, which were
/// then skipped for good (ADR 0013).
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

        foreach (var message in pending)
        {
            var result = await publisher
                .PublishAsync(message, cancellationToken)
                .ConfigureAwait(false);

            switch (result.Outcome)
            {
                case PublishOutcome.Accepted:
                    // Not cancellable: the event is already out, and a shutdown that skipped this
                    // write would send it a second time.
                    await reader
                        .MarkDispatchedAsync(message, CancellationToken.None)
                        .ConfigureAwait(false);
                    dispatched++;

                    break;

                case PublishOutcome.Rejected:
                    await reader
                        .MarkFailedAsync(message, Shorten(result.Error), CancellationToken.None)
                        .ConfigureAwait(false);
                    rejected++;

                    break;

                default:
                    // The rest of the batch would fail the same way. The row is left untouched.
                    return new OutboxDispatchBatch(
                        dispatched,
                        rejected,
                        HasMore: false,
                        result.Error ?? "The broker is unavailable.");
            }
        }

        // A refused event is still pending, so fetching again at once would spend its remaining
        // attempts in moments. It waits for the next pass instead.
        return new OutboxDispatchBatch(
            dispatched,
            rejected,
            HasMore: pending.Count == batchSize && rejected == 0,
            Unavailable: null);
    }

    private static string? Shorten(string? error) =>
        error?.Length > OutboxMessage.MaxErrorLength ? error[..OutboxMessage.MaxErrorLength] : error;
}
