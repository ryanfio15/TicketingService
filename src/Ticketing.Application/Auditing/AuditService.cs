using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Auditing;

/// <summary>Reads the audit trail (spec section 12, CLAUDE.md invariant 9).</summary>
/// <param name="entries">Audit log reads.</param>
public sealed class AuditService(IAuditQuery entries)
{
    /// <summary>Reads a page of audit entries, most recent first.</summary>
    /// <param name="entityName">Restrict to one entity type, e.g. <c>Product</c>.</param>
    /// <param name="entityId">Restrict to one row's trail.</param>
    /// <param name="from">Earliest timestamp to include.</param>
    /// <param name="to">Latest timestamp to include, exclusive.</param>
    /// <param name="cursor">Opaque cursor from a previous page, or null to start.</param>
    /// <param name="limit">Requested page size; clamped to the allowed range.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of audit entries, or a cursor or filter error.</returns>
    public async Task<Result<Page<AuditEntryResponse>>> ListAsync(
        string? entityName,
        string? entityId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        // Asking for one row's trail without saying which type it is would match ids across
        // entity types, which is never what the caller means.
        if (!string.IsNullOrWhiteSpace(entityId) && string.IsNullOrWhiteSpace(entityName))
        {
            return Result<Page<AuditEntryResponse>>.Failure(AuditQueryErrors.EntityRequiredWithId);
        }

        var before = Cursor.DecodeTimestamped(cursor);
        if (before.IsFailure)
        {
            return Result<Page<AuditEntryResponse>>.Failure(before.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        var rows = await entries
            .ListAsync(
                string.IsNullOrWhiteSpace(entityName) ? null : entityName.Trim(),
                string.IsNullOrWhiteSpace(entityId) ? null : entityId.Trim(),
                from,
                to,
                before.Value,
                pageSize + 1,
                cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var page = (hasMore ? rows.Take(pageSize) : rows).ToList();

        var nextCursor = hasMore && page.Count > 0
            ? Cursor.Encode(page[^1].At, page[^1].Id)
            : null;

        return Result<Page<AuditEntryResponse>>.Success(
            new Page<AuditEntryResponse>(page.Select(ToResponse).ToList(), nextCursor));
    }

    private static AuditEntryResponse ToResponse(AuditEntry entry) => new(
        entry.Id,
        entry.ActorId,
        entry.EntityName,
        entry.EntityId,
        entry.Action,
        entry.Before,
        entry.After,
        entry.At);
}

/// <summary>An audit entry as returned by the API.</summary>
/// <param name="Id">Identity.</param>
/// <param name="ActorId">Who performed the action: a user subject or a client id.</param>
/// <param name="EntityName">The entity type that changed, e.g. <c>Product</c>.</param>
/// <param name="EntityId">Identity of the row that changed.</param>
/// <param name="Action">What was done, e.g. <c>Created</c> or <c>Published</c>.</param>
/// <param name="Before">JSON snapshot before the change, if applicable.</param>
/// <param name="After">JSON snapshot after the change, if applicable.</param>
/// <param name="At">When the change happened, in UTC.</param>
public sealed record AuditEntryResponse(
    Guid Id,
    string ActorId,
    string EntityName,
    string EntityId,
    string Action,
    string? Before,
    string? After,
    DateTimeOffset At);

/// <summary>Error codes raised when querying the audit log.</summary>
public static class AuditQueryErrors
{
    /// <summary>An entity id was given without the entity type it belongs to.</summary>
    public static readonly Error EntityRequiredWithId = new(
        "AUDIT_ENTITY_REQUIRED_WITH_ID",
        "Supply entity together with entityId, so the trail is unambiguous.");
}
