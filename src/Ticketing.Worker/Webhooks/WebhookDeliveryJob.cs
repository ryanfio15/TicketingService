using Microsoft.Extensions.Options;
using Ticketing.Application.Webhooks;

namespace Ticketing.Worker.Webhooks;

/// <summary>
/// Fans outbox events out to subscribers and attempts the deliveries that are due
/// (spec section 8).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own context.</param>
/// <param name="options">Interval and batch sizes.</param>
/// <param name="timeProvider">The clock the timer runs on.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// Both halves run in one job but as two passes. Fan-out writes the rows that record what is
/// owed; dispatch attempts them. Keeping them in one job keeps the ordering obvious — an event
/// fanned out this pass is attempted in the same pass — while keeping them as separate passes
/// means a subscriber that times out delays only the attempts after it, not the recording of what
/// everybody else is owed.
///
/// The job declares no tenant. Both passes run for every organization at once and carry the
/// organization on each row, so the EF query filters are bypassed explicitly in the repository
/// rather than silently binding <c>Guid.Empty</c> (ADR 0007).
/// </remarks>
internal sealed partial class WebhookDeliveryJob(
    IServiceScopeFactory services,
    IOptions<WebhookDeliveryOptions> options,
    TimeProvider timeProvider,
    ILogger<WebhookDeliveryJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;

        JobStarted(logger, settings.IntervalSeconds, settings.DispatchBatchSize);

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(settings.IntervalSeconds),
            timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await RunPassAsync(settings, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // A background loop must not die on one bad pass.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PassFailed(logger, ex);
            }
        }
    }

    private async Task RunPassAsync(
        WebhookDeliveryOptions settings,
        CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();

        var fanOut = scope.ServiceProvider.GetRequiredService<WebhookFanOutService>();
        var dispatch = scope.ServiceProvider.GetRequiredService<WebhookDispatchService>();

        var fannedOut = await fanOut
            .FanOutAsync(settings.FanOutBatchSize, cancellationToken)
            .ConfigureAwait(false);

        if (fannedOut.DeliveriesCreated > 0)
        {
            DeliveriesCreated(logger, fannedOut.DeliveriesCreated, fannedOut.EventsConsidered);
        }

        var attempted = await dispatch
            .DispatchAsync(settings.DispatchBatchSize, cancellationToken)
            .ConfigureAwait(false);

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
