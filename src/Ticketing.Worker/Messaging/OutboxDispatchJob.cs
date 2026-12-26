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
        var settings = options.Value;
        await using var scope = services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<IOutboxReader>();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        var pending = await reader
            .ListPendingAsync(settings.BatchSize, settings.MaxAttempts, cancellationToken)
            .ConfigureAwait(false);

        var dispatched = 0;

        foreach (var message in pending)
        {
            var published = await publisher
                .PublishAsync(message.Type, message.Payload, cancellationToken)
                .ConfigureAwait(false);

            if (published)
            {
                await reader.MarkDispatchedAsync(message, cancellationToken).ConfigureAwait(false);
                dispatched++;
            }
            else
            {
                await reader
                    .MarkFailedAsync(message, "publish failed", cancellationToken)
                    .ConfigureAwait(false);

                // Stop the pass. If the broker is down, the rest of the batch will fail too, and
                // burning every message's attempt budget against one outage would push them past
                // the limit and out of the queue for reasons that had nothing to do with them.
                break;
            }
        }

        if (dispatched > 0)
        {
            EventsDispatched(logger, dispatched);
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
}
