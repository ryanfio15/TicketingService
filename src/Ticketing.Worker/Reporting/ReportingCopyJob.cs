using Microsoft.Extensions.Options;
using Ticketing.Infrastructure.Reporting;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Worker.Reporting;

/// <summary>Copies what changed on every shard to the reporting database (ADR 0021).</summary>
/// <param name="shards">The databases to work on.</param>
/// <param name="options">How often to run.</param>
/// <param name="timeProvider">Clock.</param>
/// <param name="logger">Diagnostics.</param>
internal sealed partial class ReportingCopyJob(
    ShardScopes shards,
    IOptions<ReportingCopyOptions> options,
    TimeProvider timeProvider,
    ILogger<ReportingCopyJob> logger) : LockedJobService(shards, timeProvider)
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
            .GetRequiredService<ReportingCopier>()
            .CopyAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    [LoggerMessage(
        EventId = 1930,
        Level = LogLevel.Information,
        Message = "Copy to the reporting database started. Interval {IntervalSeconds}s.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds);

    [LoggerMessage(
        EventId = 1931,
        Level = LogLevel.Error,
        Message = "Shard {Shard}: Copy to the reporting database failed. Lists and reports stay as they were and the next pass retries.")]
    private static partial void PassFailed(ILogger logger, string shard, Exception exception);
}
