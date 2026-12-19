using Ticketing.Domain.Inventory;

namespace Ticketing.Application.Inventory;

/// <summary>Outcome of a successful hold placement.</summary>
/// <param name="HoldId">The hold that now owns the units.</param>
/// <param name="Remaining">
/// Units still available after this hold, as observed inside the same statement that took them.
/// Advisory the instant it is returned — another buyer may already have taken more — but it is
/// the only count in the system that was never stale, so it is worth surfacing.
/// </param>
public sealed record HoldPlacement(Guid HoldId, int Remaining);

/// <summary>A pool's counters as they stood when read.</summary>
/// <param name="PoolId">The pool.</param>
/// <param name="SlotId">The slot it belongs to.</param>
/// <param name="ChannelId">The channel it is reserved for, or null for the shared pool.</param>
/// <param name="Capacity">Units that exist.</param>
/// <param name="Held">Units inside an active hold.</param>
/// <param name="Sold">Units sold.</param>
/// <remarks>
/// A snapshot rather than the <see cref="InventoryPool"/> aggregate, so that nothing read on a
/// hot path can be mutated and saved. Handing back a tracked entity whose counters look editable
/// is an invitation to the exact read-check-write this interface exists to prevent.
/// </remarks>
public sealed record PoolSnapshot(
    Guid PoolId,
    Guid SlotId,
    Guid? ChannelId,
    int Capacity,
    int Held,
    int Sold)
{
    /// <summary>Units a buyer could still take, as at the moment of reading. Advisory.</summary>
    public int Available => Capacity - Held - Sold;
}

/// <summary>
/// The only route by which inventory counters change (CLAUDE.md invariant 1,
/// docs/design/phase1.md section 6).
/// </summary>
/// <remarks>
/// <para>
/// Every method here is a conditional statement that checks and writes in one step. No method
/// reads a counter, decides in C#, and writes it back — that pattern is what oversells, and no
/// amount of care at the call site fixes it, because the gap between the read and the write is
/// where the other buyer gets in.
/// </para>
/// <para>
/// Implemented with Dapper and hand-written SQL rather than EF Core, because the statement's
/// exact shape is the invariant. An ORM that rewrote it into a read and an update would quietly
/// break the one rule this interface exists to keep.
/// </para>
/// </remarks>
public interface IInventoryRepository
{
    /// <summary>
    /// Takes units for a hold, and records the hold, in one transaction.
    /// </summary>
    /// <param name="hold">
    /// The hold to place. Already validated, and already carrying the id it will be stored
    /// under, so the caller knows the id even if the attempt fails.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The placement, or null when the pool did not have the units. Null is the ordinary,
    /// expected answer under contention — the API turns it into
    /// <see cref="InventoryErrors.Insufficient"/> and a 409 — not an error condition.
    /// </returns>
    /// <remarks>
    /// Either both the counter change and the hold row happen, or neither does. A counter raised
    /// without a hold row would strand units: held by nothing, released by nobody, and invisible
    /// until someone reconciled the table by hand.
    /// </remarks>
    Task<HoldPlacement?> PlaceHoldAsync(Hold hold, CancellationToken cancellationToken);

    /// <summary>Reads a pool's current counters.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="channelId">The channel for a dedicated pool, or null for the shared pool.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The pool, or null when the slot has none.</returns>
    /// <remarks>
    /// For deciding which pool to hold against and for admin reads. The numbers it returns are
    /// advisory: never branch on <c>Available</c> and then write, or this interface's whole
    /// purpose has been bypassed.
    /// </remarks>
    Task<PoolSnapshot?> FindPoolAsync(
        Guid slotId,
        Guid? channelId,
        CancellationToken cancellationToken);
}
