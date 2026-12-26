using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Messaging;
using Ticketing.Domain.Messaging;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Messaging;

/// <summary>EF Core implementation of <see cref="IOutbox"/>.</summary>
/// <param name="context">The write-side context.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// Stages the row on the caller's context so the caller's <c>SaveChanges</c> commits it alongside
/// the change it describes (invariant 5). It deliberately has no save of its own.
/// </remarks>
internal sealed class EfOutbox(
    TicketingDbContext context,
    ITenantContext tenantContext,
    TimeProvider timeProvider) : IOutbox
{
    /// <inheritdoc />
    public void Queue(string type, string payload) =>
        Queue(tenantContext.OrganizationId, type, payload);

    /// <inheritdoc />
    public void Queue(Guid organizationId, string type, string payload)
    {
        var message = OutboxMessage.Queue(
            organizationId,
            type,
            payload,
            timeProvider.GetUtcNow());

        if (message.IsSuccess)
        {
            context.OutboxMessages.Add(message.Value);
        }
    }
}

/// <summary>EF Core implementation of <see cref="IOutboxReader"/>.</summary>
/// <param name="context">The write-side context.</param>
/// <param name="timeProvider">The clock.</param>
internal sealed class EfOutboxReader(
    TicketingDbContext context,
    TimeProvider timeProvider) : IOutboxReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxMessage>> ListPendingAsync(
        int batchSize,
        int maxAttempts,
        CancellationToken cancellationToken) =>
        await context.OutboxMessages
            // Cross-tenant by design: the dispatcher has no tenant, and this is the escape hatch
            // docs/progress.md recorded as needed for exactly this job.
            .IgnoreQueryFilters()
            .Where(m => m.DispatchedAt == null && m.AttemptCount < maxAttempts)
            .OrderBy(m => m.OccurredAt)
            .Take(batchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task MarkDispatchedAsync(
        OutboxMessage message,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        message.MarkDispatched(timeProvider.GetUtcNow());
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task MarkFailedAsync(
        OutboxMessage message,
        string? error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        message.MarkFailed(error);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
