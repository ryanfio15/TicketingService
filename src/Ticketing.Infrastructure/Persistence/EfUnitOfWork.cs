using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Common;
using Ticketing.Domain.Common;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Persistence;

/// <summary>
/// Commits the current <see cref="TicketingDbContext"/> as one transaction.
/// </summary>
/// <param name="context">The write-side context.</param>
/// <param name="sharedData">Copies edited venues, channels and partners to the shards.</param>
internal sealed class EfUnitOfWork(
    TicketingDbContext context,
    SharedDataCopier sharedData) : IUnitOfWork
{
    /// <inheritdoc />
    /// <exception cref="StaleResourceException">
    /// The row changed between being read and written. Translated here rather than letting
    /// <see cref="DbUpdateConcurrencyException"/> escape, so the API can answer 412 without
    /// referencing EF Core types outside Infrastructure.
    /// </exception>
    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var shared = sharedData.FindPending();
            var written = await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            await sharedData.CopySavedAsync(shared).ConfigureAwait(false);

            return written;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new StaleResourceException(ConcurrencyErrors.ETagStale, ex);
        }
    }

    /// <inheritdoc />
    /// <exception cref="StaleResourceException">
    /// The row changed between being read and written.
    /// </exception>
    public async Task SaveChangesAsync(
        Func<CancellationToken, Task> alsoInTransaction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(alsoInTransaction);

        try
        {
            await context.Database.CreateExecutionStrategy().ExecuteAsync(
                async token =>
                {
                    await using var transaction = await context.Database
                        .BeginTransactionAsync(token)
                        .ConfigureAwait(false);

                    // Not accepted until the commit, so a retry writes the same changes again.
                    await context
                        .SaveChangesAsync(acceptAllChangesOnSuccess: false, token)
                        .ConfigureAwait(false);

                    await alsoInTransaction(token).ConfigureAwait(false);
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            context.ChangeTracker.AcceptAllChanges();
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new StaleResourceException(ConcurrencyErrors.ETagStale, ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> TrySaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // The caller asked to be told rather than thrown at. Nothing was written, and the
            // writer that beat us has applied the same outcome.
            //
            // The losing changes are dropped. Left staged, they would be written again by the
            // next save on this context, lose again, and fail whatever that save was for -- which
            // for the reconciler is every remaining order in its batch.
            foreach (var entry in context.ChangeTracker.Entries()
                .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .ToList())
            {
                entry.State = EntityState.Detached;
            }

            return false;
        }
    }
}

/// <summary>
/// Thrown when a write loses an optimistic concurrency check at the database.
/// </summary>
/// <remarks>
/// An exception rather than a <see cref="Result"/> because by the time SaveChanges fails the
/// use case has already decided to commit; there is no sensible value to return and nothing
/// further the service can do. The API maps it to the same 412 as the pre-check.
/// </remarks>
public sealed class StaleResourceException : Exception
{
    /// <param name="error">The domain error to report.</param>
    /// <param name="innerException">The provider exception that caused it.</param>
    public StaleResourceException(Error error, Exception? innerException)
        : base(error?.Message ?? "The resource changed since it was read.", innerException) =>
        Error = error ?? ConcurrencyErrors.ETagStale;

    /// <summary>Creates the exception with the default stale-resource error.</summary>
    public StaleResourceException()
        : this(ConcurrencyErrors.ETagStale, null)
    {
    }

    /// <param name="message">Ignored in favour of the error's message; required by analyzers.</param>
    public StaleResourceException(string message)
        : base(message) => Error = ConcurrencyErrors.ETagStale;

    /// <param name="message">Ignored in favour of the error's message; required by analyzers.</param>
    /// <param name="innerException">The provider exception that caused it.</param>
    public StaleResourceException(string message, Exception innerException)
        : base(message, innerException) => Error = ConcurrencyErrors.ETagStale;

    /// <summary>The domain error this exception reports.</summary>
    public Error Error { get; }
}
