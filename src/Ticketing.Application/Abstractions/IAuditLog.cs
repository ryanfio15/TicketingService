namespace Ticketing.Application.Abstractions;

/// <summary>
/// Stages audit rows for the current unit of work.
/// </summary>
/// <remarks>
/// Staging rather than writing is deliberate: the audit row must commit in the same transaction
/// as the change it describes (CLAUDE.md invariant 9), so it is written by
/// <see cref="IUnitOfWork.SaveChangesAsync"/> along with everything else, not independently.
/// </remarks>
public interface IAuditLog
{
    /// <summary>Stages an audit row describing a change.</summary>
    /// <param name="entity">Entity type name, e.g. <c>Venue</c>.</param>
    /// <param name="entityId">Identity of the changed row.</param>
    /// <param name="action">What was done, e.g. <c>Created</c>, <c>CapacityChanged</c>.</param>
    /// <param name="before">Optional JSON snapshot before the change.</param>
    /// <param name="after">Optional JSON snapshot after the change.</param>
    void Record(
        string entity,
        string entityId,
        string action,
        string? before = null,
        string? after = null);
}
