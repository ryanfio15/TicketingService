namespace Ticketing.Application.Abstractions;

/// <summary>
/// Commits everything staged by repositories and the audit log as one transaction.
/// </summary>
/// <remarks>
/// A single commit point is what lets CLAUDE.md's invariants 5 and 9 hold: the outbox message
/// and the audit row describing a change are written in the same transaction as the change
/// itself, so there is no window where one exists without the other.
/// </remarks>
public interface IUnitOfWork
{
    /// <summary>Commits the staged changes.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The number of state entries written.</returns>
    Task<int> SaveChangesAsync(CancellationToken cancellationToken);

    /// <summary>Commits the staged changes together with a set-based statement.</summary>
    /// <param name="alsoInTransaction">
    /// Work to run after the staged changes are written and before they commit. It may run more
    /// than once if the database connection fails, so it must have no effect outside the database.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <remarks>
    /// For a change that touches too many rows to load, such as every ticket for a slot.
    /// </remarks>
    Task SaveChangesAsync(
        Func<CancellationToken, Task> alsoInTransaction,
        CancellationToken cancellationToken);

    /// <summary>Commits the staged changes, reporting a lost concurrency race as a value.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// True when the commit applied; false when another writer changed the same rows first and
    /// nothing was written.
    /// </returns>
    /// <remarks>
    /// <para>
    /// For the at-least-once paths, where losing the race is an ordinary outcome rather than a
    /// client error. A provider delivers the same event twice, often concurrently: both read the
    /// order at the same row version, one commits, and the other's UPDATE matches no rows. That
    /// is not a stale ETag to report — the work the second delivery was going to do has just been
    /// done by the first, so the honest answer is success, which also stops the provider
    /// retrying something that is complete.
    /// </para>
    /// <para>
    /// Separate from <see cref="SaveChangesAsync"/> rather than changing its behaviour, because
    /// on an admin edit a lost race genuinely is a <c>412</c> the caller must see and retry.
    /// Which of the two a path wants is a decision the path has to make deliberately.
    /// </para>
    /// </remarks>
    Task<bool> TrySaveChangesAsync(CancellationToken cancellationToken);
}
