namespace Ticketing.Application.Abstractions;

/// <summary>
/// Lets one worker instance at a time run a given background job (spec section 13).
/// </summary>
public interface IJobLock
{
    /// <summary>Takes a job's lock if nobody holds it. Never waits.</summary>
    /// <param name="jobName">The job. The same name must be used by every instance.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>
    /// The held lock, released by disposing it; or null when another instance is running the job,
    /// in which case this one should skip the pass and try again on its next tick.
    /// </returns>
    Task<IAsyncDisposable?> TryAcquireAsync(string jobName, CancellationToken cancellationToken);
}
