using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Sharding;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.ShardOps;

/// <summary>
/// Carries out what an operator asked of the databases: runs the moves that are due, takes each one to the
/// state it was told to reach, and deletes the copies a finished move left behind
/// ([ADR 0028](../../docs/design/adr/0028-shards-are-controlled-by-a-person.md)).
/// </summary>
/// <param name="services">Creates a scope for each piece of work.</param>
/// <param name="options">How often it looks.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// <b>It decides nothing.</b> Every move it runs is one a person asked for, and every state it advances was
/// asked for the same way. Until ADR 0028 a planner here chose them from the sales calendar; what is left is
/// the part that has to be a program because it takes minutes and has to survive a restart.
/// </para>
/// <para>
/// Everything it needs is in the databases, so it can be stopped at any time and another instance goes on.
/// Only one may run a pass at a time. The one thing it never does by itself is allow a database to be deleted.
/// </para>
/// </remarks>
internal sealed partial class ShardOpsService(
    IServiceScopeFactory services,
    IOptions<ShardOpsOptions> options,
    TimeProvider timeProvider,
    ILogger<ShardOpsService> logger) : BackgroundService
{
    /// <summary>Old copies are deleted under this number. Moves count from 1.</summary>
    private const int CleanUp = 0;

    private readonly Dictionary<int, Task> _running = [];

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Started(logger, options.Value.IntervalSeconds);

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(options.Value.IntervalSeconds), timeProvider);

        try
        {
            do
            {
                try
                {
                    await RunPassAsync(stoppingToken).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Tried again in the next pass. Nothing is decided on half the facts.
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    PassFailed(logger, ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown, not a failure.
        }

        // They are cancelled too, and undo what they can.
        await Task.WhenAll(_running.Values).ConfigureAwait(false);
    }

    private async Task RunPassAsync(CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();

        // One instance at a time. A second one takes over when the first is gone.
        await using var held = await scope.ServiceProvider.GetRequiredService<IJobLock>()
            .TryAcquireAsync(nameof(ShardOpsService), cancellationToken)
            .ConfigureAwait(false);

        if (held is null)
        {
            return;
        }

        var lifecycle = scope.ServiceProvider.GetRequiredService<ShardLifecycle>();

        await lifecycle.ListConfiguredAsync(cancellationToken).ConfigureAwait(false);
        await scope.ServiceProvider.GetRequiredService<ShardCatalog>()
            .RefreshAsync(cancellationToken).ConfigureAwait(false);

        // One database that fails does not hold up the others.
        foreach (var shard in await lifecycle.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await TryAsync(shard.Name, () => ContinueAsync(lifecycle, shard, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var done in _running.Where(work => work.Value.IsCompleted).Select(work => work.Key).ToList())
        {
            _running.Remove(done);
        }

        // Beside the passes, because copying a big event takes minutes. The mover allows one per database.
        var mover = scope.ServiceProvider.GetRequiredService<SliceMover>();

        foreach (var move in await mover.ListDueAsync(cancellationToken).ConfigureAwait(false))
        {
            Start(move, with => with.RunAsync(move, cancellationToken), cancellationToken);
        }

        Start(CleanUp, with => with.DeleteOldCopiesAsync(cancellationToken), cancellationToken);
    }

    /// <summary>Takes a database one step further towards the state somebody asked it to reach.</summary>
    /// <remarks>
    /// Each step is long enough to be worth retrying rather than holding a request open: creating a database
    /// takes a minute or more, and archiving one copies a backup and then checks it.
    /// </remarks>
    private static async Task ContinueAsync(
        ShardLifecycle lifecycle,
        ShardStatus shard,
        CancellationToken cancellationToken)
    {
        switch (shard.State)
        {
            case ShardState.Provisioning:
                await lifecycle.ProvisionAsync(shard.Name, cancellationToken).ConfigureAwait(false);
                break;

            case ShardState.Draining:
                await lifecycle.ContinueDrainAsync(shard.Name, cancellationToken).ConfigureAwait(false);
                break;

            case ShardState.Empty:
                await lifecycle.ArchiveAsync(shard.Name, cancellationToken).ConfigureAwait(false);
                break;

            // Never without a person's approval, recorded by "approve-removal" or the admin API.
            case ShardState.Archived when shard.RemovalApprovedBy is not null:
                await lifecycle.RemoveAsync(shard.Name, cancellationToken).ConfigureAwait(false);
                break;

            default:
                break;
        }
    }

    private void Start(int number, Func<SliceMover, Task> work, CancellationToken cancellationToken)
    {
        if (!_running.ContainsKey(number))
        {
            _running[number] = RunAsync(work, cancellationToken);
        }
    }

    private async Task RunAsync(Func<SliceMover, Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            await work(scope.ServiceProvider.GetRequiredService<SliceMover>()).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown, not a failure.
        }
#pragma warning disable CA1031 // It is still on the list, and started again in the next pass.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            MoveFailed(logger, ex);
        }
    }

    private async Task TryAsync(string shard, Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Tried again in the next pass.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            StepFailed(logger, shard, ex);
        }
    }

    [LoggerMessage(EventId = 2000, Level = LogLevel.Information,
        Message = "Shard operations started. What an operator asked for is looked at each {IntervalSeconds}s; "
            + "nothing is decided here.")]
    private static partial void Started(ILogger logger, int intervalSeconds);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Error,
        Message = "Could not look after the databases. Trying again in the next pass.")]
    private static partial void PassFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error,
        Message = "A move or clean-up stopped. It will go on later.")]
    private static partial void MoveFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Error,
        Message = "Could not continue with {Shard}. Trying again in the next pass.")]
    private static partial void StepFailed(ILogger logger, string shard, Exception exception);
}
