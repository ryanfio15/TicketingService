using System.Data.SqlTypes;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Abstractions;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>
/// Asks every shard the same question, for lists and reports that span events.
/// </summary>
/// <param name="catalog">The configured shards.</param>
/// <param name="context">The scope's own context, used when there is only one database.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <remarks>
/// Read only. If one shard is down the whole question fails, because a list or report that silently
/// leaves events out is worse than an error. The reporting database of design section 3 replaces this
/// once there are too many shards to ask.
/// </remarks>
internal sealed class ShardFanOut(
    ShardCatalog catalog,
    TicketingDbContext context,
    ITenantContext tenantContext)
{
    /// <summary>
    /// SQL Server's order for ids, which differs from .NET's. Merged pages have to use it, or a
    /// cursor taken from one page would skip rows on the next.
    /// </summary>
    public static readonly IComparer<Guid> IdOrder =
        Comparer<Guid>.Create((x, y) => new SqlGuid(x).CompareTo(new SqlGuid(y)));

    /// <summary>Runs an EF Core query on every shard.</summary>
    /// <typeparam name="T">What each shard answers.</typeparam>
    /// <param name="query">The query. It must not track or save anything.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One answer per shard, the control database's first.</returns>
    public async Task<IReadOnlyList<T>> QueryAsync<T>(
        Func<TicketingDbContext, CancellationToken, Task<T>> query,
        CancellationToken cancellationToken)
    {
        if (!catalog.IsSharded)
        {
            return [await query(context, cancellationToken).ConfigureAwait(false)];
        }

        return await Task.WhenAll(catalog.All.Select(async shard =>
        {
            var options = new DbContextOptionsBuilder<TicketingDbContext>();
            TicketingDbOptions.Configure(options, shard.ConnectionString);

            await using var shardContext = new TicketingDbContext(options.Options, tenantContext);

            return await query(shardContext, cancellationToken).ConfigureAwait(false);
        })).ConfigureAwait(false);
    }

    /// <summary>Runs hand-written SQL on every shard.</summary>
    /// <typeparam name="T">What each shard answers.</typeparam>
    /// <param name="query">The query.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One answer per shard, the control database's first.</returns>
    public async Task<IReadOnlyList<T>> QuerySqlAsync<T>(
        Func<SqlConnection, Task<T>> query,
        CancellationToken cancellationToken) =>
        await Task.WhenAll(catalog.All.Select(async shard =>
        {
            await using var connection = new SqlConnection(shard.ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            return await query(connection).ConfigureAwait(false);
        })).ConfigureAwait(false);
}
