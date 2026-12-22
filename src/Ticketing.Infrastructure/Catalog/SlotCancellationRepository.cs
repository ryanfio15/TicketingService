using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Domain.Catalog;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Catalog;

/// <summary>EF Core persistence for slot cancellations.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class SlotCancellationRepository(TicketingDbContext context)
    : ISlotCancellationRepository
{
    /// <inheritdoc />
    public void Add(SlotCancellation cancellation) => context.SlotCancellations.Add(cancellation);

    /// <inheritdoc />
    public Task<SlotCancellation?> FindBySlotAsync(
        Guid slotId,
        CancellationToken cancellationToken) =>
        context.SlotCancellations.FirstOrDefaultAsync(c => c.SlotId == slotId, cancellationToken);

    /// <inheritdoc />
    public Task<SlotCancellation?> FindBySlotCrossTenantAsync(
        Guid slotId,
        CancellationToken cancellationToken) =>
        context.SlotCancellations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.SlotId == slotId, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SlotCancellation>> ListUnfinishedAsync(
        int limit,
        CancellationToken cancellationToken) =>
        await context.SlotCancellations
            .IgnoreQueryFilters()
            .Where(c => c.Status != SlotCancellationStatus.Completed)
            .OrderBy(c => c.RequestedAt)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}
