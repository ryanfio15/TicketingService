using Microsoft.Extensions.Options;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Worker.Sharding;

/// <summary>
/// Copies the venues, channels and partners to every shard, repairing any that missed an edit.
/// </summary>
/// <param name="shards">The databases to work on.</param>
/// <param name="options">How often to run.</param>
/// <param name="timeProvider">Clock.</param>
/// <param name="logger">Diagnostics.</param>
internal sealed partial class SharedDataJob(
    ShardScopes shards,
    IOptions<SharedDataOptions> options,
    TimeProvider timeProvider,
    ILogger<SharedDataJob> logger) : LockedJobService(shards, timeProvider)
{
    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() => JobStarted(logger, options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnPassFailed(ShardScope shard, Exception exception) =>
        PassFailed(logger, shard.Name, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(
        ShardScope shard,
        CancellationToken cancellationToken)
    {
        await using var scope = shard.CreateAsyncScope();

        await scope.ServiceProvider
            .GetRequiredService<SharedDataCopier>()
            .CopyAllAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    [LoggerMessage(
        EventId = 1910,
        Level = LogLevel.Information,
        Message = "Shared data copy started; every shard is brought up to date each {IntervalSeconds}s.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds);

    [LoggerMessage(
        EventId = 1911,
        Level = LogLevel.Error,
        Message = "Shard {Shard}: Shared data copy failed. The shard keeps its old copy until a pass succeeds.")]
    private static partial void PassFailed(ILogger logger, string shard, Exception exception);
}
