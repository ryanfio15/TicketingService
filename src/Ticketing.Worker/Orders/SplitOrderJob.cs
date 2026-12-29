using Microsoft.Extensions.Options;
using Ticketing.Application.Orders;
using Ticketing.Application.Sharding;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Worker.Orders;

/// <summary>
/// Finishes paid orders that span databases when the request that began them could not
/// (docs/design/phase2-scale-out.md section 7).
/// </summary>
/// <param name="shards">The databases to work on.</param>
/// <param name="options">Interval and batch size.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
internal sealed partial class SplitOrderJob(
    ShardScopes shards,
    IOptions<SplitOrderOptions> options,
    TimeProvider timeProvider,
    ILogger<SplitOrderJob> logger) : LockedJobService(shards, timeProvider)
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
        IReadOnlyList<Guid> due;

        await using (var scope = shard.CreateAsyncScope())
        {
            due = await scope.ServiceProvider
                .GetRequiredService<IShardTaskRepository>()
                .ListDueOrdersAsync(Clock.GetUtcNow(), options.Value.BatchSize, cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var orderId in due)
        {
            // A scope each, so nothing left over from one order is saved with the next.
            await using var scope = shard.CreateAsyncScope();

            try
            {
                await scope.ServiceProvider
                    .GetRequiredService<SplitOrderService>()
                    .ContinueAsync(orderId, cancellationToken)
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One order that cannot be finished must not hold up the others.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                OrderFailed(logger, orderId, shard.Name, ex);
            }
        }
    }

    [LoggerMessage(
        EventId = 1520,
        Level = LogLevel.Information,
        Message = "Split order job started. Interval {IntervalSeconds}s.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds);

    [LoggerMessage(
        EventId = 1521,
        Level = LogLevel.Error,
        Message = "Shard {Shard}: could not look for unfinished split orders. Trying again.")]
    private static partial void PassFailed(ILogger logger, string shard, Exception exception);

    [LoggerMessage(
        EventId = 1522,
        Level = LogLevel.Error,
        Message = "Order {OrderId} on shard {Shard} could not be continued. Trying again.")]
    private static partial void OrderFailed(
        ILogger logger,
        Guid orderId,
        string shard,
        Exception exception);
}
