using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Auditing;
using Ticketing.Domain.Auditing;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Auditing;

/// <summary>EF Core implementation of <see cref="IAuditQuery"/>.</summary>
/// <param name="shards">Asks every shard, for lists that span events.</param>
internal sealed class EfAuditQuery(ShardFanOut shards) : IAuditQuery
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
        var pages = await shards
            .QueryAsync(
                async (shard, token) =>
                {
                    var query = shard.AuditEntries.AsNoTracking();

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
                        .ToListAsync(token)
                        .ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);

        // Each shard's page is already in this order, so one page of the merged list is certain to be
        // among them.
        return [.. pages
            .SelectMany(page => page)
            .OrderByDescending(entry => entry.At)
            .ThenByDescending(entry => entry.Id, ShardFanOut.IdOrder)
            .Take(limit)];
    }
}
