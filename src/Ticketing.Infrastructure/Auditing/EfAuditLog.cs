using Ticketing.Application.Abstractions;
using Ticketing.Domain.Auditing;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Auditing;

/// <summary>
/// Stages audit rows on the current context so they commit with the change they describe.
/// </summary>
/// <param name="context">The write-side context.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="currentActor">Who is making the change.</param>
/// <param name="timeProvider">Clock. Never <c>DateTimeOffset.UtcNow</c> (CLAUDE.md).</param>
internal sealed class EfAuditLog(
    TicketingDbContext context,
    ITenantContext tenantContext,
    ICurrentActor currentActor,
    TimeProvider timeProvider) : IAuditLog
{
    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// The entry was incomplete. An audit row with gaps is worse than a failed request: it
    /// records that something happened while losing who did it, so this fails the operation
    /// rather than writing a partial row or silently skipping it.
    /// </exception>
    public void Record(
        string entity,
        string entityId,
        string action,
        string? before = null,
        string? after = null) =>
        RecordFor(
            tenantContext.OrganizationId,
            currentActor.ActorId,
            entity,
            entityId,
            action,
            before,
            after);

    /// <inheritdoc />
    public void RecordFor(
        Guid organizationId,
        string actorId,
        string entity,
        string entityId,
        string action,
        string? before = null,
        string? after = null)
    {
        var entry = AuditEntry.Record(
            organizationId,
            actorId,
            entity,
            entityId,
            action,
            timeProvider.GetUtcNow(),
            before,
            after);

        if (entry.IsFailure)
        {
            throw new InvalidOperationException(
                $"Could not record audit entry: {entry.Error.Code} {entry.Error.Message}");
        }

        context.AuditEntries.Add(entry.Value);
    }
}
