using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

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
/// <param name="configuration">Application configuration.</param>
internal sealed class SqlConnectionFactory(IConfiguration configuration) : ISqlConnectionFactory
{
    /// <inheritdoc />
    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        // Resolved per call, for the same reason AddInfrastructure resolves it lazily: reading
        // configuration at registration time ignores sources added later, which is how the
        // integration tests once ended up writing to the developer's own database.
        var connectionString = configuration.GetConnectionString("Ticketing")
            ?? throw new InvalidOperationException("Connection string 'Ticketing' is not configured.");

        var connection = new SqlConnection(connectionString);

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
