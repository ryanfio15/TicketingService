using Microsoft.Extensions.DependencyInjection;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Every shard in use, as something a background job can run on.</summary>
/// <param name="catalog">The configured shards.</param>
/// <param name="services">Creates the scopes.</param>
public sealed class ShardScopes(ShardCatalog catalog, IServiceScopeFactory services)
{
    /// <summary>One entry per shard, the control database first.</summary>
    public IReadOnlyList<ShardScope> All =>
        [.. catalog.All.Select(shard => new ShardScope(shard, services))];

    /// <summary>
    /// Runs a loop for every shard in use, side by side. A shard that is added gets its loop then, and the
    /// loop of one that is removed is cancelled.
    /// </summary>
    /// <param name="loop">Runs until it is cancelled.</param>
    /// <param name="cancellationToken">Ends all of them.</param>
    /// <returns>A task that completes when every loop has ended.</returns>
    public async Task RunLoopsAsync(
        Func<ShardScope, CancellationToken, Task> loop,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(loop);

        var running = new Dictionary<string, (CancellationTokenSource Stop, Task Loop)>(StringComparer.Ordinal);

        try
        {
            while (true)
            {
                // Before the list is read, so that no change falls in between.
                var changed = catalog.WaitForChangeAsync(cancellationToken);
                var current = All;

                foreach (var name in running.Keys.Except(current.Select(shard => shard.Name)).ToList())
                {
                    running.Remove(name, out var gone);
                    await StopAsync(gone).ConfigureAwait(false);
                }

                foreach (var shard in current.Where(shard => !running.ContainsKey(shard.Name)))
                {
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    running[shard.Name] = (stop, loop(shard, stop.Token));
                }

                await changed.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown, not a failure.
        }

        await Task.WhenAll(running.Values.Select(StopAsync)).ConfigureAwait(false);
    }

    private static async Task StopAsync((CancellationTokenSource Stop, Task Loop) job)
    {
        using (job.Stop)
        {
            await job.Stop.CancelAsync().ConfigureAwait(false);

            try
            {
                await job.Loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // It was waiting for its next pass.
            }
        }
    }
}
