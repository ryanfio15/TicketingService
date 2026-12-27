using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Webhooks;

namespace Ticketing.Worker.Webhooks;

/// <summary>
/// Fans outbox events out to subscribers and attempts the deliveries that are due
/// (spec section 8).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own context.</param>
/// <param name="options">Interval and batch sizes.</param>
/// <param name="timeProvider">The clock the timer runs on.</param>
/// <param name="jobLock">Keeps the job to one worker instance at a time.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// Both halves run in one job but as two passes. Fan-out writes the rows that record what is
/// owed; dispatch attempts them. Keeping them in one job keeps the ordering obvious — an event
/// fanned out this pass is attempted in the same pass — while keeping them as separate passes
/// means a subscriber that times out never delays the recording of what everybody is owed.
///
/// The job declares no tenant. Both passes run for every organization at once and carry the
/// organization on each row, so the EF query filters are bypassed explicitly in the repository
/// rather than silently binding <c>Guid.Empty</c> (ADR 0007).
/// </remarks>
internal sealed partial class WebhookDeliveryJob(
    IServiceScopeFactory services,
    IOptions<WebhookDeliveryOptions> options,
    TimeProvider timeProvider,
    IJobLock jobLock,
    ILogger<WebhookDeliveryJob> logger) : LockedJobService(jobLock, timeProvider)
{
    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() =>
        JobStarted(logger, options.Value.IntervalSeconds, options.Value.DispatchBatchSize);

    /// <inheritdoc />
    protected override void OnPassFailed(Exception exception) => PassFailed(logger, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var limits = new WebhookDispatchLimits(
            settings.DispatchBatchSize,
            settings.PartnerBatchSize,
            settings.Concurrency,
            settings.PartnerConcurrency);

        bool hasMore;

        // Keeps going while full batches are waiting, so a burst clears as fast as partners take it
        // instead of one batch per tick.
        do
        {
            // A scope each, so the context does not go on tracking every row already handled.
            await using var scope = services.CreateAsyncScope();

            var fannedOut = await scope.ServiceProvider
                .GetRequiredService<WebhookFanOutService>()
                .FanOutAsync(settings.FanOutBatchSize, cancellationToken)
                .ConfigureAwait(false);

            var attempted = await scope.ServiceProvider
                .GetRequiredService<WebhookDispatchService>()
                .DispatchAsync(limits, cancellationToken)
                .ConfigureAwait(false);

            Report(fannedOut, attempted);
            hasMore = fannedOut.HasMore || attempted.HasMore;
        }
        while (hasMore);
    }

    private void Report(WebhookFanOutBatch fannedOut, WebhookDispatchBatch attempted)
    {
        if (fannedOut.DeliveriesCreated > 0)
        {
            DeliveriesCreated(logger, fannedOut.DeliveriesCreated, fannedOut.EventsConsidered);
        }

        if (attempted.Attempted > 0)
        {
            DeliveriesAttempted(
                logger,
                attempted.Delivered,
                attempted.Failed,
                attempted.DeadLettered);
        }

        if (attempted.DeadLettered > 0)
        {
            // Worth its own line at warning level: spec section 8 expects an admin to go and look
            // at these, and nothing prompts them to unless something says so.
            DeadLettered(logger, attempted.DeadLettered);
        }
    }
    [LoggerMessage(
        EventId = 1500,
        Level = LogLevel.Information,
        Message = "Webhook delivery started. Interval {IntervalSeconds}s, batch {BatchSize}.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds, int batchSize);

    [LoggerMessage(
        EventId = 1501,
        Level = LogLevel.Information,
        Message = "Created {Created} webhook deliveries from {Events} events.")]
    private static partial void DeliveriesCreated(ILogger logger, int created, int events);

    [LoggerMessage(
        EventId = 1502,
        Level = LogLevel.Information,
        Message = "Webhook deliveries: {Delivered} delivered, {Failed} retrying, {DeadLettered} dead-lettered.")]
    private static partial void DeliveriesAttempted(
        ILogger logger,
        int delivered,
        int failed,
        int deadLettered);

    [LoggerMessage(
        EventId = 1503,
        Level = LogLevel.Warning,
        Message = "{Count} webhook deliveries exhausted their retry window and need an admin.")]
    private static partial void DeadLettered(ILogger logger, int count);

    [LoggerMessage(
        EventId = 1504,
        Level = LogLevel.Error,
        Message = "Webhook delivery pass failed. Deliveries stay queued and are retried.")]
    private static partial void PassFailed(ILogger logger, Exception exception);
}
