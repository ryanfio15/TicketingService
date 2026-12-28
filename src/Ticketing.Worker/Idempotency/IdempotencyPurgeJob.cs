using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Idempotency;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Worker.Idempotency;

/// <summary>
/// Deletes idempotency records that are no longer useful (docs/design/phase1.md section 13).
/// </summary>
/// <param name="shards">The databases to work on.</param>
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
    ShardScopes shards,
    IOptions<IdempotencyPurgeOptions> options,
    TimeProvider timeProvider,
    ILogger<IdempotencyPurgeJob> logger) : LockedJobService(shards, timeProvider)
{
    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() =>
        JobStarted(logger, options.Value.CompletedRetentionHours, options.Value.InProgressRetentionMinutes);

    /// <inheritdoc />
    protected override void OnPassFailed(ShardScope shard, Exception exception) =>
        PurgeFailed(logger, shard.Name, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(
        ShardScope shard,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var now = Clock.GetUtcNow();
        var total = 0;

        for (var pass = 0; pass < settings.MaxPassesPerTick; pass++)
        {
            await using var scope = shard.CreateAsyncScope();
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
        Message = "Shard {Shard}: Idempotency purge failed. Records stay until the next pass succeeds.")]
    private static partial void PurgeFailed(
        ILogger logger,
        string shard,
        Exception exception);
}
