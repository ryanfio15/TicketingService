using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Auditing;
using Ticketing.Domain.Auditing;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Auditing;

/// <summary>EF Core implementation of <see cref="IAuditQuery"/>.</summary>
/// <param name="context">The write-side context. Reads here are tracked-free and read-only.</param>
internal sealed class EfAuditQuery(TicketingDbContext context) : IAuditQuery
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditEntry>> ListAsync(
        string? entityName,
        string? entityId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        (DateTimeOffset At, Guid Id)? before,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = context.AuditEntries.AsNoTracking();

        if (entityName is not null)
        {
            query = query.Where(a => a.EntityName == entityName);
        }

        if (entityId is not null)
        {
            query = query.Where(a => a.EntityId == entityId);
        }

        if (from is not null)
        {
            query = query.Where(a => a.At >= from.Value);
        }

        if (to is not null)
        {
            query = query.Where(a => a.At < to.Value);
        }

        if (before is { } cursor)
        {
            // Newest first, so the seek walks backwards: everything strictly before the last
            // row of the previous page in (At, Id) order.
            query = query.Where(a =>
                a.At < cursor.At || (a.At == cursor.At && a.Id < cursor.Id));
        }

        return await query
            .OrderByDescending(a => a.At)
            .ThenByDescending(a => a.Id)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
