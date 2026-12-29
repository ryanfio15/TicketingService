using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>
/// Stops the "process" at a chosen point: from then on nothing it does reaches a database.
/// </summary>
/// <remarks>
/// A point is just before or just after a command or a commit. Those are the only moments that matter,
/// because between them nothing changes that outlives the process.
/// </remarks>
internal sealed class ProcessKiller : DbCommandInterceptor, IDbTransactionInterceptor
{
    private int _left;

    /// <summary>Whether the process was stopped.</summary>
    public bool IsDead { get; private set; }

    /// <summary>Stops the process at a point.</summary>
    /// <param name="point">Which one, counting from 1.</param>
    public void KillAt(int point)
    {
        IsDead = false;
        _left = point;
    }

    /// <summary>Starts the process again, and leaves it alone.</summary>
    public void Restart()
    {
        IsDead = false;
        _left = 0;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) => Pass(result);

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default) => Pass(result);

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default) => Pass(result);

    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result,
        CancellationToken cancellationToken = default) => Pass(result);

    public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default) => Pass(result);

    public ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default) => Pass(result);

    public Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default) => Pass(true).AsTask();

    private ValueTask<T> Pass<T>(T result)
    {
        if (_left > 0 && --_left == 0)
        {
            IsDead = true;
        }

        return IsDead ? throw new ProcessKilledException() : ValueTask.FromResult(result);
    }
}

/// <summary>The process was stopped here.</summary>
internal sealed class ProcessKilledException : Exception
{
    public ProcessKilledException() : base("The process was stopped here.")
    {
    }

    public ProcessKilledException(string message) : base(message)
    {
    }

    public ProcessKilledException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
