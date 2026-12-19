using Microsoft.Extensions.Options;
using Ticketing.Application.Messaging;

namespace Ticketing.Worker.Messaging;

/// <summary>
/// Publishes queued outbox events to the broker (CLAUDE.md invariant 5).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own context.</param>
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
    IServiceScopeFactory services,
    IOptions<OutboxDispatchOptions> options,
    TimeProvider timeProvider,
    ILogger<OutboxDispatchJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;

        JobStarted(logger, settings.IntervalSeconds, settings.BatchSize);

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(settings.IntervalSeconds),
            timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await DispatchAsync(settings, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // A background loop must not die on one bad pass.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                DispatchFailed(logger, ex);
            }
        }
    }

    private async Task DispatchAsync(
        OutboxDispatchOptions settings,
        CancellationToken cancellationToken)
    {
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
