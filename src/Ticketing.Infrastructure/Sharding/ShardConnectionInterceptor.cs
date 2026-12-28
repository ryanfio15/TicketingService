using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>
/// Opens every EF Core connection on the scope's current shard.
/// </summary>
/// <param name="session">The scope's shard.</param>
/// <remarks>
/// The context is built before the shard is known: middleware reads the caller's status through it
/// before the request's id has been looked at. EF Core closes its connection between operations, so
/// choosing the database at each open is enough, and nothing that uses the context has to know.
/// </remarks>
internal sealed class ShardConnectionInterceptor(ShardSession session) : DbConnectionInterceptor
{
    /// <inheritdoc />
    public override InterceptionResult ConnectionOpening(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result)
    {
        Point(connection);

        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        Point(connection);

        return ValueTask.FromResult(result);
    }

    // Always assigned, never compared first: a connection that has been open hides its password, so
    // its text differs from the configured one even when it already points at the right place.
    private void Point(DbConnection connection) =>
        connection.ConnectionString = session.Current.ConnectionString;
}
