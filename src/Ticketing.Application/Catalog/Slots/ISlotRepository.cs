using Ticketing.Domain.Catalog;

namespace Ticketing.Application.Catalog.Slots;

/// <summary>Persistence for the <see cref="Slot"/> aggregate.</summary>
public interface ISlotRepository
{
    /// <summary>Stages a batch of new slots for insert.</summary>
    /// <param name="slots">The slots to add.</param>
    void AddRange(IEnumerable<Slot> slots);

    /// <summary>Loads a slot for modification.</summary>
    /// <param name="id">The slot id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked slot, or null when it does not exist in this organization.</returns>
    Task<Slot?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Whether a slot belongs to a venue.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="venueId">The venue a gate device is stationed at.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the slot's product belongs to that venue.</returns>
    /// <remarks>
    /// For the manifest, which must not hand a device another building's admission list. Answers
    /// without the tenant filter because a gate token carries a venue rather than an
    /// organization, and the venue is the narrower claim.
    /// </remarks>
    Task<bool> IsAtVenueAsync(Guid slotId, Guid venueId, CancellationToken cancellationToken);

    /// <summary>Loads a slot without the tenant filter.</summary>
    /// <param name="id">The slot id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked slot, or null when no such slot exists in any organization.</returns>
    /// <remarks>
    /// For the confirmation paths only. The provider webhook and the reconciler issue tickets
    /// without a tenant — they learn the organization from the payment — and issuance needs the
    /// slot's start and end for the entry window. The id always comes from an order line the
    /// caller already loaded, never from a client (ADR 0007).
    /// </remarks>
    Task<Slot?> GetCrossTenantAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads one page of a product's slots in start order.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="from">Earliest start to include, or null for no lower bound.</param>
    /// <param name="to">Latest start to include, exclusive, or null for no upper bound.</param>
    /// <param name="afterStart">
    /// Exclusive lower bound from the cursor, as a start instant and id pair, or null to start.
    /// </param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Up to <paramref name="limit"/> slots, ordered by start then id.</returns>
    Task<IReadOnlyList<Slot>> ListAsync(
        Guid productId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        (DateTimeOffset StartsAt, Guid Id)? afterStart,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns which of the given start instants a product already has slots for.
    /// </summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="starts">The candidate start instants.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The subset of <paramref name="starts"/> that already exist.</returns>
    /// <remarks>
    /// Used to refuse a bulk create before writing anything, so re-running a recurrence rule
    /// reports a clear conflict instead of relying on the unique index to abort mid-insert.
    /// </remarks>
    Task<IReadOnlyCollection<DateTimeOffset>> ExistingStartsAsync(
        Guid productId,
        IReadOnlyCollection<DateTimeOffset> starts,
        CancellationToken cancellationToken);
}
