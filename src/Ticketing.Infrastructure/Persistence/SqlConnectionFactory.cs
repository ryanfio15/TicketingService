using Microsoft.Data.SqlClient;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Persistence;

/// <summary>Opens connections for the Dapper hot paths.</summary>
/// <remarks>
/// The hot paths deliberately do not borrow <c>TicketingDbContext</c>'s connection. Holds,
/// availability and redemption run their own statements with their own transactions, and sharing
/// EF Core's connection would couple them to whatever that context has open — including an
/// ambient transaction from an unrelated <c>SaveChanges</c>, which would hold the inventory row
/// lock for the lifetime of that unit of work instead of a few milliseconds.
/// </remarks>
internal interface ISqlConnectionFactory
{
    /// <summary>Opens a new connection.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>An open connection. The caller disposes it.</returns>
    Task<SqlConnection> OpenAsync(CancellationToken cancellationToken);
}

/// <inheritdoc />
/// <param name="session">Which shard the current scope works on.</param>
internal sealed class SqlConnectionFactory(ShardSession session) : ISqlConnectionFactory
{
    /// <inheritdoc />
    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(session.Current.ConnectionString);

        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }
}
