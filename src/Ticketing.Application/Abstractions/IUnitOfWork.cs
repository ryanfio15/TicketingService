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
}
