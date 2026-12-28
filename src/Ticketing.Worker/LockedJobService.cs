using Ticketing.Application.Abstractions;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Worker;

/// <summary>
/// A background job that runs on a timer on every shard, on one worker instance at a time for each
/// (spec section 13).
/// </summary>
/// <param name="shards">The databases to work on. Each has its own timer and lock.</param>
/// <param name="timeProvider">The clock the interval is measured on.</param>
/// <remarks>
/// The loop lives here rather than in each job so that taking the lock is not something a new job
/// can forget: a job supplies its interval and one pass, and has no way to run unlocked.
///
/// The shards run side by side, so a slow or unreachable one does not hold up the others. A job that
/// remembers anything between passes has to remember it per shard.
/// </remarks>
internal abstract class LockedJobService(
    ShardScopes shards,
    TimeProvider timeProvider) : BackgroundService
{
    /// <summary>The clock. Jobs read it here instead of capturing their own copy.</summary>
    protected TimeProvider Clock { get; } = timeProvider;

    /// <summary>How often a pass is attempted.</summary>
    protected abstract TimeSpan Interval { get; }

    /// <summary>
    /// Name of the job's lock. The type's name, so renaming a job lets the old and new versions
    /// overlap once during the deployment that renames it.
    /// </summary>
    private string LockName => GetType().Name;

    /// <summary>Runs one pass. Called only while this instance holds the job's lock.</summary>
    /// <param name="shard">The database this pass works on.</param>
    /// <param name="cancellationToken">Signalled when the host is stopping.</param>
    protected abstract Task RunPassAsync(ShardScope shard, CancellationToken cancellationToken);

    /// <summary>Logs that the job's loop is running.</summary>
    protected abstract void OnStarted();

    /// <summary>Logs a pass that threw. The loop carries on.</summary>
    /// <param name="shard">The database the pass was for.</param>
    /// <param name="exception">What went wrong.</param>
    protected abstract void OnPassFailed(ShardScope shard, Exception exception);

    /// <inheritdoc />
    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        OnStarted();

        await Task.WhenAll(shards.All.Select(shard => RunLoopAsync(shard, stoppingToken)))
            .ConfigureAwait(false);
    }

    private async Task RunLoopAsync(ShardScope shard, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, Clock);

        // The first tick waits one interval, so instances starting together in a deployment are
        // not all contending for the same rows before any of them is settled.
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using var scope = shard.CreateAsyncScope();

                await using var held = await scope.ServiceProvider
                    .GetRequiredService<IJobLock>()
                    .TryAcquireAsync(LockName, stoppingToken)
                    .ConfigureAwait(false);

                if (held is not null)
                {
                    await RunPassAsync(shard, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown, not a failure.
                break;
            }
#pragma warning disable CA1031 // A background loop must not die on one bad pass.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                // Swallowing here is the point. If a transient fault ended the loop, the job
                // would stop for good with no symptom but the work that quietly stopped
                // happening. It is logged, and tried again on the next tick.
                OnPassFailed(shard, ex);
            }
        }
    }
}
