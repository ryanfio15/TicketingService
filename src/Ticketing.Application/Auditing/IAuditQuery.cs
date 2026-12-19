using Ticketing.Domain.Auditing;

namespace Ticketing.Application.Auditing;

/// <summary>Reads the append-only audit log.</summary>
/// <remarks>
/// Separate from <see cref="Abstractions.IAuditLog"/>, which only stages new rows. Keeping the
/// write port write-only means a service that records an action cannot accidentally read the
/// trail, and the two have different callers: every write path uses the first, only the admin
/// endpoint uses this.
/// </remarks>
public interface IAuditQuery
{
    /// <summary>Reads one page of audit entries, most recent first.</summary>
    /// <param name="entityName">Restrict to one entity type, or null for all.</param>
    /// <param name="entityId">Restrict to one row's trail, or null for all.</param>
    /// <param name="from">Earliest timestamp to include, or null for no lower bound.</param>
    /// <param name="to">Latest timestamp to include, exclusive, or null for no upper bound.</param>
    /// <param name="before">
    /// Exclusive upper bound from the cursor, as a timestamp and id pair, or null to start.
    /// </param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Up to <paramref name="limit"/> entries, newest first.</returns>
    Task<IReadOnlyList<AuditEntry>> ListAsync(
        string? entityName,
        string? entityId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        (DateTimeOffset At, Guid Id)? before,
        int limit,
        CancellationToken cancellationToken);
}
