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
    /// <summary>Records a sensitive action whose tenant and actor are not ambient.</summary>
    /// <param name="organizationId">The tenant the action belongs to.</param>
    /// <param name="actorId">Who or what performed it.</param>
    /// <param name="entity">Entity type name.</param>
    /// <param name="entityId">Identity of the changed row.</param>
    /// <param name="action">What was done.</param>
    /// <param name="before">Optional JSON snapshot before the change.</param>
    /// <param name="after">Optional JSON snapshot after the change.</param>
    /// <remarks>
    /// For the paths that have no request behind them. A provider webhook applying an exchange is
    /// a sensitive action that invariant 9 requires an entry for, but it arrives with no token:
    /// no tenant, no actor. Taking them from ambient context there produced an incomplete entry
    /// and a 500 — the same shape of mistake ADR 0007 describes, with the actor in place of the
    /// tenant. The caller supplies both because the caller is the only one that knows them.
    /// </remarks>
    void RecordFor(
        Guid organizationId,
        string actorId,
        string entity,
        string entityId,
        string action,
        string? before = null,
        string? after = null);

    void Record(
        string entity,
        string entityId,
        string action,
        string? before = null,
        string? after = null);
}
