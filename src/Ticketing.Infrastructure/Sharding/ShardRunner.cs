using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Sharding;

namespace Ticketing.Infrastructure.Sharding;

/// <inheritdoc />
/// <param name="services">Creates the scope the work runs in.</param>
internal sealed class ShardRunner(IServiceScopeFactory services) : IShardRunner
{
    /// <inheritdoc />
    public async Task<T> RunNearAsync<TService, T>(
        Guid id,
        Func<TService, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
        where TService : notnull
    {
        ArgumentNullException.ThrowIfNull(work);

        // Its own scope, and so its own context: rows from two databases must never be tracked, or
        // saved, together.
        await using var scope = services.CreateAsyncScope();

        await scope.ServiceProvider
            .GetRequiredService<IShardRouter>()
            .RouteToAsync(id, cancellationToken)
            .ConfigureAwait(false);

        return await work(scope.ServiceProvider.GetRequiredService<TService>(), cancellationToken)
            .ConfigureAwait(false);
    }
}
