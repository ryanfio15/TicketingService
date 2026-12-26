using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Ticketing.Application.Abstractions;

namespace Ticketing.Infrastructure.Persistence;

/// <summary>
/// <see cref="IJobLock"/> on SQL Server application locks (ADR 0012).
/// </summary>
/// <param name="connections">Opens the connection each held lock lives on.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// The lock belongs to a database session, held open for as long as the job runs. That is what
/// makes it safe to crash while holding one: SQL Server releases it when the session ends, so
/// there is no expiry to choose and no stale lock to clear by hand.
/// </remarks>
internal sealed partial class SqlJobLock(
    ISqlConnectionFactory connections,
    ILogger<SqlJobLock> logger) : IJobLock
{
    /// <inheritdoc />
    public async Task<IAsyncDisposable?> TryAcquireAsync(
        string jobName,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);

        var resource = $"ticketing-job:{jobName}";
        var connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var parameters = new DynamicParameters();
            parameters.Add("Resource", resource);
            parameters.Add("LockMode", "Exclusive");
            parameters.Add("LockOwner", "Session");
            parameters.Add("LockTimeout", 0);
            parameters.Add("Result", dbType: DbType.Int32, direction: ParameterDirection.ReturnValue);

            await connection.ExecuteAsync(new CommandDefinition(
                "sp_getapplock",
                parameters,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            var result = parameters.Get<int>("Result");

            if (result >= 0)
            {
                return new HeldLock(connection, resource, logger);
            }

            // -1 is "somebody else has it". Anything lower is a fault, and reading a fault as
            // "busy" would leave the job silently never running anywhere.
            if (result != -1)
            {
                throw new InvalidOperationException(
                    $"sp_getapplock answered {result} for '{resource}'.");
            }

            HeldElsewhere(logger, jobName);
        }
        catch
        {
            await DiscardAsync(connection).ConfigureAwait(false);

            throw;
        }

        await connection.DisposeAsync().ConfigureAwait(false);

        return null;
    }

    /// <summary>Closes a session that may still hold a lock, without returning it to the pool.</summary>
    /// <remarks>
    /// A pooled connection keeps its session, and therefore its locks, until something reuses it.
    /// Handing one back while it still holds a lock would stop the job on every instance.
    /// </remarks>
    private static async ValueTask DiscardAsync(SqlConnection connection)
    {
        SqlConnection.ClearPool(connection);
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    [LoggerMessage(
        EventId = 1800,
        Level = LogLevel.Debug,
        Message = "Job {JobName} is running on another instance. Skipping this pass.")]
    private static partial void HeldElsewhere(ILogger logger, string jobName);

    [LoggerMessage(
        EventId = 1801,
        Level = LogLevel.Warning,
        Message = "Could not release {Resource} cleanly. Its connection was closed instead.")]
    private static partial void ReleaseFailed(ILogger logger, string resource, Exception exception);

    private sealed class HeldLock(
        SqlConnection connection,
        string resource,
        ILogger logger) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                // No cancellation token: a worker shutting down is the case that most needs its
                // locks released, because its replacement is already waiting for them.
                await connection.ExecuteAsync(
                    "sp_releaseapplock",
                    new { Resource = resource, LockOwner = "Session" },
                    commandType: CommandType.StoredProcedure).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Failing to release must not replace the outcome of the job itself.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ReleaseFailed(logger, resource, ex);
                await DiscardAsync(connection).ConfigureAwait(false);

                return;
            }

            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
