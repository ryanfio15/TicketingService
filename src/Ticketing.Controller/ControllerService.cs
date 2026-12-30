using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Sharding.Planning;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Controller;

/// <summary>Looks after the shards every minute, and runs the moves beside that.</summary>
/// <param name="services">Creates a scope for each piece of work.</param>
/// <param name="options">How often it looks.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
internal sealed partial class ControllerService(
    IServiceScopeFactory services,
    IOptions<PlannerOptions> options,
    TimeProvider timeProvider,
    ILogger<ControllerService> logger) : BackgroundService
{
    // Old copies are deleted under this number. Moves count from 1.
    private const int CleanUp = 0;

    private readonly Dictionary<int, Task> _running = [];

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.IntervalSeconds), timeProvider);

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

        // One controller at a time. A second one takes over when the first is gone.
        await using var held = await scope.ServiceProvider.GetRequiredService<IJobLock>()
            .TryAcquireAsync(nameof(ShardController), cancellationToken)
            .ConfigureAwait(false);

        if (held is null)
        {
            return;
        }

        var controller = scope.ServiceProvider.GetRequiredService<ShardController>();
        await controller.RunPassAsync(cancellationToken).ConfigureAwait(false);

        foreach (var done in _running.Where(work => work.Value.IsCompleted).Select(work => work.Key).ToList())
        {
            _running.Remove(done);
        }

        // Beside the passes, because copying a big event takes minutes. The mover allows one per shard.
        foreach (var move in await controller.ListMovesAsync(cancellationToken).ConfigureAwait(false))
        {
            Start(move, mover => mover.RunAsync(move, cancellationToken), cancellationToken);
        }

        Start(CleanUp, mover => mover.DeleteOldCopiesAsync(cancellationToken), cancellationToken);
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

    [LoggerMessage(EventId = 2000, Level = LogLevel.Error,
        Message = "Could not look after the shards. Trying again in the next pass.")]
    private static partial void PassFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Error, Message = "A move or clean-up stopped. It will go on later.")]
    private static partial void MoveFailed(ILogger logger, Exception exception);
}
