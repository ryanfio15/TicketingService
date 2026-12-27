using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Messaging;

namespace Ticketing.Worker.Messaging;

/// <summary>
/// Publishes queued outbox events to the broker (CLAUDE.md invariant 5).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own context.</param>
/// <param name="options">Interval, batch size and attempt limit.</param>
/// <param name="timeProvider">The clock the timer runs on.</param>
/// <param name="jobLock">Keeps the job to one worker instance at a time.</param>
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
    IServiceScopeFactory services,
    IOptions<OutboxDispatchOptions> options,
    TimeProvider timeProvider,
    IJobLock jobLock,
    ILogger<OutboxDispatchJob> logger) : LockedJobService(jobLock, timeProvider)
{
    private readonly BrokerBackoff _backoff = new(timeProvider);

    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() =>
        JobStarted(logger, options.Value.IntervalSeconds, options.Value.BatchSize);

    /// <inheritdoc />
    protected override void OnPassFailed(Exception exception) => DispatchFailed(logger, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(CancellationToken cancellationToken)
    {
        if (!_backoff.CanTry)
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
            await using var scope = services.CreateAsyncScope();

            batch = await scope.ServiceProvider
                .GetRequiredService<OutboxDispatchService>()
                .DispatchAsync(settings.BatchSize, settings.MaxAttempts, cancellationToken)
                .ConfigureAwait(false);

            dispatched += batch.Dispatched;
            RecordBroker(batch);
        }
        while (batch.HasMore);

        if (dispatched > 0)
        {
            EventsDispatched(logger, dispatched);
        }
    }

    private void RecordBroker(OutboxDispatchBatch batch)
    {
        if (batch.Dispatched + batch.Rejected > 0 && _backoff.RecordAvailable())
        {
            BrokerRecovered(logger);
        }

        if (batch.Unavailable is not null && _backoff.RecordUnavailable())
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
        Message = "Outbox dispatch pass failed. Events stay queued and are retried.")]
    private static partial void DispatchFailed(ILogger logger, Exception exception);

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
