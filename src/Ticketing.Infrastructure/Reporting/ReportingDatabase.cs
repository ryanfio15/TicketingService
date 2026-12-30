using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Reporting;
using Ticketing.Domain.Common;
using Ticketing.Domain.Reporting;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Reporting;

/// <summary>Where lists and reports read (ADR 0021).</summary>
/// <param name="catalog">The configured databases.</param>
/// <param name="context">The scope's own context, used when there is no reporting database.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
internal sealed class ReportingDatabase(
    ShardCatalog catalog,
    TicketingDbContext context,
    ITenantContext tenantContext) : IReportingStatus
{
    /// <summary>Opens a connection for hand-written SQL.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>An open connection. The caller disposes it.</returns>
    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(catalog.Reporting.ConnectionString);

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

    /// <summary>Runs an EF Core query.</summary>
    /// <typeparam name="T">What it answers.</typeparam>
    /// <param name="query">The query. It must not track or save anything.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The answer.</returns>
    public async Task<T> QueryAsync<T>(
        Func<TicketingDbContext, CancellationToken, Task<T>> query,
        CancellationToken cancellationToken)
    {
        if (!catalog.HasReportingDatabase)
        {
            return await query(context, cancellationToken).ConfigureAwait(false);
        }

        var options = new DbContextOptionsBuilder<TicketingDbContext>();
        TicketingDbOptions.Configure(options, catalog.Reporting.ConnectionString);

        await using var reporting = new TicketingDbContext(options.Options, tenantContext);

        return await query(reporting, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Result<DateTimeOffset?>> CheckAsync(CancellationToken cancellationToken)
    {
        if (!catalog.HasReportingDatabase)
        {
            return Result<DateTimeOffset?>.Success(null);
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        var copies = (await connection
            .QueryAsync<(string ShardName, DateTimeOffset CopiedAt)>(new CommandDefinition(
                "SELECT ShardName, CopiedAt FROM ReportingCopies;",
                cancellationToken: cancellationToken))
            .ConfigureAwait(false))
            .ToDictionary(copy => copy.ShardName, copy => copy.CopiedAt, StringComparer.Ordinal);

        // Read once: a shard can be added meanwhile.
        var shards = catalog.All;

        // A report that silently leaves a database out would look like a correct one.
        return shards.All(shard => copies.ContainsKey(shard.Name))
            ? Result<DateTimeOffset?>.Success(shards.Min(shard => copies[shard.Name]))
            : Result<DateTimeOffset?>.Failure(ReportingErrors.NotReady);
    }
}
