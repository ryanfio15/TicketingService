using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Domain.Catalog;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Catalog;

/// <summary>EF Core implementation of <see cref="ISlotRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class SlotRepository(TicketingDbContext context) : ISlotRepository
{
    /// <inheritdoc />
    public void AddRange(IEnumerable<Slot> slots) => context.Slots.AddRange(slots);

    /// <inheritdoc />
    public Task<Slot?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Slots.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<bool> IsAtVenueAsync(
        Guid slotId,
        Guid venueId,
        CancellationToken cancellationToken) =>
        context.Slots
            .IgnoreQueryFilters()
            .Where(s => s.Id == slotId)
            .Join(
                context.Products.IgnoreQueryFilters(),
                slot => slot.ProductId,
                product => product.Id,
                (_, product) => product.VenueId)
            .AnyAsync(id => id == venueId, cancellationToken);

    /// <inheritdoc />
    public Task<Slot?> GetCrossTenantAsync(Guid id, CancellationToken cancellationToken) =>
        context.Slots
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Slot>> ListAsync(
        Guid productId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        (DateTimeOffset StartsAt, Guid Id)? afterStart,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = context.Slots.AsNoTracking().Where(s => s.ProductId == productId);

        if (from is not null)
        {
            query = query.Where(s => s.StartsAt >= from.Value);
        }

        if (to is not null)
        {
            query = query.Where(s => s.StartsAt < to.Value);
        }

        if (afterStart is { } after)
        {
            // Seek, not skip: everything strictly after the last row of the previous page in
            // (StartsAt, Id) order. The id tie-breaks slots sharing one start instant.
            query = query.Where(s =>
                s.StartsAt > after.StartsAt
                || (s.StartsAt == after.StartsAt && s.Id > after.Id));
        }

        return await query
            .OrderBy(s => s.StartsAt)
            .ThenBy(s => s.Id)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<DateTimeOffset>> ExistingStartsAsync(
        Guid productId,
        IReadOnlyCollection<DateTimeOffset> starts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(starts);

        if (starts.Count == 0)
        {
            return [];
        }

        // Bounded by the batch ceiling, so the generated IN list stays within what SQL Server
        // accepts. Narrowed by the range first so the index seek does the work.
        var earliest = starts.Min();
        var latest = starts.Max();

        var candidates = await context.Slots
            .AsNoTracking()
            .Where(s => s.ProductId == productId
                && s.StartsAt >= earliest
                && s.StartsAt <= latest)
            .Select(s => s.StartsAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var requested = starts.ToHashSet();

        return candidates.Where(requested.Contains).ToList();
    }
}
