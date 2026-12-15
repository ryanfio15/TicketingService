using Ticketing.Domain.Common;

namespace Ticketing.Domain.Auditing;

/// <summary>
/// Append-only record of who changed what, and when. Sensitive actions (refunds, voids,
/// capacity changes, role changes) must write one (CLAUDE.md invariant 9).
/// Rows are never updated or deleted.
/// </summary>
public sealed class AuditEntry : Entity
{
    private AuditEntry(
        Guid id,
        Guid organizationId,
        string actorId,
        string entity,
        string entityId,
        string action,
        string? before,
        string? after,
        DateTimeOffset at) : base(id)
    {
        OrganizationId = organizationId;
        ActorId = actorId;
        EntityName = entity;
        EntityId = entityId;
        Action = action;
        Before = before;
        After = after;
        At = at;
    }

    private AuditEntry()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>Identity of whoever performed the action: a user subject or a client id.</summary>
    public string ActorId { get; private set; } = string.Empty;

    /// <summary>Name of the entity type that changed, e.g. <c>Venue</c>.</summary>
    public string EntityName { get; private set; } = string.Empty;

    /// <summary>Identity of the row that changed, as a string so any key type fits.</summary>
    public string EntityId { get; private set; } = string.Empty;

    /// <summary>What was done, e.g. <c>Created</c>, <c>CapacityChanged</c>, <c>Refunded</c>.</summary>
    public string Action { get; private set; } = string.Empty;

    /// <summary>JSON snapshot before the change, if applicable.</summary>
    public string? Before { get; private set; }

    /// <summary>JSON snapshot after the change, if applicable.</summary>
    public string? After { get; private set; }

    /// <summary>When the change happened, in UTC.</summary>
    public DateTimeOffset At { get; private set; }

    /// <summary>Records an audit entry.</summary>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="actorId">User subject or client id responsible.</param>
    /// <param name="entity">Entity type name.</param>
    /// <param name="entityId">Identity of the changed row.</param>
    /// <param name="action">What was done.</param>
    /// <param name="at">When it happened. Supplied by TimeProvider, never read from the clock here.</param>
    /// <param name="before">Optional JSON snapshot before.</param>
    /// <param name="after">Optional JSON snapshot after.</param>
    /// <returns>The audit entry, or a validation error.</returns>
    public static Result<AuditEntry> Record(
        Guid organizationId,
        string? actorId,
        string? entity,
        string? entityId,
        string? action,
        DateTimeOffset at,
        string? before = null,
        string? after = null)
    {
        if (organizationId == Guid.Empty
            || string.IsNullOrWhiteSpace(actorId)
            || string.IsNullOrWhiteSpace(entity)
            || string.IsNullOrWhiteSpace(entityId)
            || string.IsNullOrWhiteSpace(action))
        {
            return Result<AuditEntry>.Failure(AuditErrors.Incomplete);
        }

        return Result<AuditEntry>.Success(new AuditEntry(
            NewId(),
            organizationId,
            actorId.Trim(),
            entity.Trim(),
            entityId.Trim(),
            action.Trim(),
            before,
            after,
            at.ToUniversalTime()));
    }
}

/// <summary>Error codes raised by <see cref="AuditEntry"/>.</summary>
public static class AuditErrors
{
    /// <summary>A required field was missing. An audit row with gaps is worse than none.</summary>
    public static readonly Error Incomplete = new(
        "AUDIT_ENTRY_INCOMPLETE",
        "An audit entry requires an organization, actor, entity, entity id and action.");
}
