using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Keeps this process's list of shards up to date while shards come and go.</summary>
/// <param name="catalog">The list.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// It may be some seconds behind. An event on a shard this process has not heard of makes it look at once,
/// and a shard is only deleted long after the last event left it.
/// </remarks>
internal sealed partial class ShardListRefresher(ShardCatalog catalog, ILogger<ShardListRefresher> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Before the other services start, which want to know all shards.
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!catalog.HasPool)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await RefreshAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            await catalog.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Sales go on with the shards that are known.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            RefreshFailed(logger, ex);
        }
    }

    [LoggerMessage(EventId = 1950, Level = LogLevel.Warning,
        Message = "Could not read the list of shards. Going on with the known ones.")]
    private static partial void RefreshFailed(ILogger logger, Exception exception);
}
