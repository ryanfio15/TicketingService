using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Ticketing.Application.Messaging;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Worker.Messaging;

/// <summary>
/// Publishes queued outbox events to the broker (CLAUDE.md invariant 5).
/// </summary>
/// <param name="shards">The databases to work on.</param>
/// <param name="options">Interval, batch size and attempt limit.</param>
/// <param name="timeProvider">The clock the timer runs on.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// The second half of the outbox pattern. Requests write event rows inside the transaction that
/// produced them and never publish; this job moves them to the broker afterwards. That is what
/// makes "an order was confirmed" and "the world was told" impossible to separate: both are in
/// the same commit, and publication is a retry away rather than a lost message.
/// </para>
/// <para>
/// Delivery is therefore at-least-once. A message published just before a crash, with its row not
/// yet marked, goes out twice — which is why consumers must deduplicate, exactly as this API does
/// for the payment provider's webhooks.
/// </para>
/// </remarks>
internal sealed partial class OutboxDispatchJob(
    ShardScopes shards,
    IOptions<OutboxDispatchOptions> options,
    TimeProvider timeProvider,
    ILogger<OutboxDispatchJob> logger) : LockedJobService(shards, timeProvider)
{
    private readonly ConcurrentDictionary<string, BrokerBackoff> _backoffs = new();

    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() =>
        JobStarted(logger, options.Value.IntervalSeconds, options.Value.BatchSize);

    /// <inheritdoc />
    protected override void OnPassFailed(ShardScope shard, Exception exception) =>
        DispatchFailed(logger, shard.Name, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(
        ShardScope shard,
        CancellationToken cancellationToken)
    {
        var backoff = _backoffs.GetOrAdd(shard.Name, _ => new BrokerBackoff(Clock));

        if (!backoff.CanTry)
        {
            return;
        }

        var settings = options.Value;
        var dispatched = 0;
        OutboxDispatchBatch batch;

        // Keeps going while full batches are waiting, so the backlog from an outage clears as fast
        // as the broker takes it instead of one batch per tick.
        do
        {
            // A scope each, so the context does not go on tracking every row already sent.
            await using var scope = shard.CreateAsyncScope();

            batch = await scope.ServiceProvider
                .GetRequiredService<OutboxDispatchService>()
                .DispatchAsync(settings.BatchSize, settings.MaxAttempts, cancellationToken)
                .ConfigureAwait(false);

            dispatched += batch.Dispatched;
            RecordBroker(backoff, batch);
        }
        while (batch.HasMore);

        if (dispatched > 0)
        {
            EventsDispatched(logger, dispatched);
        }
    }

    private void RecordBroker(BrokerBackoff backoff, OutboxDispatchBatch batch)
    {
        if (batch.Dispatched + batch.Rejected > 0 && backoff.RecordAvailable())
        {
            BrokerRecovered(logger);
        }

        if (batch.Unavailable is not null && backoff.RecordUnavailable())
        {
            BrokerUnavailable(logger, batch.Unavailable);
        }
    }
    [LoggerMessage(
        EventId = 1400,
        Level = LogLevel.Information,
        Message = "Outbox dispatch started. Interval {IntervalSeconds}s, batch {BatchSize}.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds, int batchSize);

    [LoggerMessage(
        EventId = 1401,
        Level = LogLevel.Information,
        Message = "Dispatched {Count} outbox events.")]
    private static partial void EventsDispatched(ILogger logger, int count);

    [LoggerMessage(
        EventId = 1402,
        Level = LogLevel.Error,
        Message = "Shard {Shard}: Outbox dispatch pass failed. Events stay queued and are retried.")]
    private static partial void DispatchFailed(
        ILogger logger,
        string shard,
        Exception exception);

    [LoggerMessage(
        EventId = 1403,
        Level = LogLevel.Error,
        Message = "The broker is unavailable, so events are waiting in the outbox. Retrying. {Reason}")]
    private static partial void BrokerUnavailable(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 1404,
        Level = LogLevel.Information,
        Message = "The broker is available again. Sending the events that were waiting.")]
    private static partial void BrokerRecovered(ILogger logger);
}
