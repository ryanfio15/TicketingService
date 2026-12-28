using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Infrastructure.Inventory;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Opens connections to every store before the first request needs them.</summary>
/// <param name="catalog">The configured databases.</param>
/// <param name="scopes">Runs the first Entity Framework query on each database.</param>
/// <param name="services">Provides the Redis connection.</param>
/// <remarks>
/// A connection pool opens its connections one after another. A new API instance that gets its full
/// share of a busy system's traffic at once makes hundreds of requests wait for that, for up to 20
/// seconds in the load tests.
/// </remarks>
public sealed class ConnectionWarmer(
    ShardCatalog catalog,
    ShardScopes scopes,
    IServiceProvider services)
{
    /// <summary>Fills the connection pool of every database and connects to Redis.</summary>
    /// <param name="connectionsPerShard">How many connections to open to each database.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when everything is open.</returns>
    public async Task WarmAsync(int connectionsPerShard, CancellationToken cancellationToken)
    {
        await Task.WhenAll(catalog.All.Select(
            shard => FillPoolAsync(shard, connectionsPerShard, cancellationToken))).ConfigureAwait(false);

        foreach (var shard in scopes.All)
        {
            await using var scope = shard.CreateAsyncScope();

            // Builds the model and the query pipeline, which takes far longer than the query.
            await scope.ServiceProvider.GetRequiredService<TicketingDbContext>().Products
                .IgnoreQueryFilters()
                .AsNoTracking()
                .AnyAsync(product => product.Id == Guid.Empty, cancellationToken)
                .ConfigureAwait(false);
        }

        // Connects when it is created.
        services.GetRequiredService<RedisConnection>();
    }

    private static async Task FillPoolAsync(Shard shard, int count, CancellationToken cancellationToken)
    {
        var open = new List<SqlConnection>(count);

        try
        {
            for (var i = 0; i < count; i++)
            {
                var connection = new SqlConnection(shard.ConnectionString);
                open.Add(connection);

                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Closing returns them to the pool, still connected. All at the end, or one connection
            // would be opened and reused every time.
            foreach (var connection in open)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
