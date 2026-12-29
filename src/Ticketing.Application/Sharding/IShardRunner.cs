namespace Ticketing.Application.Sharding;

/// <summary>
/// Does a piece of work on the database holding an id, apart from the caller's own unit of work.
/// </summary>
/// <remarks>
/// For the few operations that touch more than one event. The work commits by itself, so the caller has
/// to be able to stop on either side of it.
/// </remarks>
public interface IShardRunner
{
    /// <summary>Runs a service on the shard holding an id.</summary>
    /// <typeparam name="TService">The service to use there.</typeparam>
    /// <typeparam name="T">What it answers.</typeparam>
    /// <param name="id">An id naming its slice.</param>
    /// <param name="work">What to do with the service.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The answer.</returns>
    Task<T> RunNearAsync<TService, T>(
        Guid id,
        Func<TService, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
        where TService : notnull;
}
