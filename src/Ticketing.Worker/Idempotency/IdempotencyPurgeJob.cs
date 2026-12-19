using Microsoft.Extensions.Options;
using Ticketing.Application.Idempotency;

namespace Ticketing.Worker.Idempotency;

/// <summary>
/// Deletes idempotency records that are no longer useful (docs/design/phase1.md section 13).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own context.</param>
/// <param name="options">Retention windows and batch size.</param>
/// <param name="timeProvider">The clock retention is measured against.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// Two retention windows, and the short one matters more than it looks. A completed record is
/// kept for a day so a late retry still replays. An in-progress record is kept only minutes: if
/// the request holding it died, the key is stuck and the client can never retry something that
/// never finished. Clearing it is what unsticks them.
/// </remarks>
internal sealed partial class IdempotencyPurgeJob(
    IServiceScopeFactory services,
    IOptions<IdempotencyPurgeOptions> options,
    TimeProvider timeProvider,
    ILogger<IdempotencyPurgeJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;

        JobStarted(logger, settings.CompletedRetentionHours, settings.InProgressRetentionMinutes);

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(settings.IntervalSeconds),
            timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await PurgeAsync(settings, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // A background loop must not die on one bad pass.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PurgeFailed(logger, ex);
            }
        }
    }

    private async Task PurgeAsync(
        IdempotencyPurgeOptions settings,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var total = 0;

        for (var pass = 0; pass < settings.MaxPassesPerTick; pass++)
        {
            await using var scope = services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();

            var deleted = await store
                .PurgeAsync(
                    now.AddHours(-settings.CompletedRetentionHours),
                    now.AddMinutes(-settings.InProgressRetentionMinutes),
                    settings.BatchSize,
                    cancellationToken)
                .ConfigureAwait(false);

            total += deleted;

            if (deleted < settings.BatchSize)
            {
                break;
            }
        }

        if (total > 0)
        {
            RecordsPurged(logger, total);
        }
    }

    [LoggerMessage(
        EventId = 1300,
        Level = LogLevel.Information,
        Message = "Idempotency purge started. Completed kept {CompletedHours}h, in-progress {InProgressMinutes}m.")]
    private static partial void JobStarted(ILogger logger, int completedHours, int inProgressMinutes);

    [LoggerMessage(
        EventId = 1301,
        Level = LogLevel.Information,
        Message = "Purged {Count} idempotency records.")]
    private static partial void RecordsPurged(ILogger logger, int count);

    [LoggerMessage(
        EventId = 1302,
        Level = LogLevel.Error,
        Message = "Idempotency purge failed. Records stay until the next pass succeeds.")]
    private static partial void PurgeFailed(ILogger logger, Exception exception);
}
