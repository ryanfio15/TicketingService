using Ticketing.Domain.Auditing;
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
/// <param name="AllowsSharedFallback">
/// Whether this channel's sales may fall back to the shared pool once the allotment is spent.
/// </param>
/// <param name="ReleaseAt">When unsold allotment units return to the shared pool, if ever.</param>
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
    int Sold,
    bool AllowsSharedFallback = false,
    DateTimeOffset? ReleaseAt = null)
{
    /// <summary>Units a buyer could still take, as at the moment of reading. Advisory.</summary>
    public int Available => Capacity - Held - Sold;
}

/// <summary>Outcome of setting a channel allotment.</summary>
/// <param name="AllotmentApplied">
/// Whether the allotment row accepted the new size. False means the channel has already committed
/// more units than the requested size.
/// </param>
/// <param name="SharedApplied">
/// Whether the shared pool accepted the matching change. False means it did not have that many
/// uncommitted units to give.
/// </param>
/// <remarks>
/// Both are true or nothing was written: the two sides move in one transaction, because an
/// allotment that grew without the shared pool shrinking would invent capacity out of nothing.
/// The two flags exist only so the caller can say <em>which</em> side refused.
/// </remarks>
public sealed record AllotmentChange(bool AllotmentApplied, bool SharedApplied)
{
    /// <summary>Whether the allotment was set.</summary>
    public bool Applied => AllotmentApplied && SharedApplied;
}

/// <summary>A hold's identifying details, for cache eviction and diagnostics.</summary>
/// <param name="HoldId">The hold.</param>
/// <param name="SlotId">The slot it holds units of.</param>
/// <param name="PoolId">The pool the units came from.</param>
/// <param name="Quantity">How many units.</param>
/// <param name="Status">Its lifecycle state when read. Advisory, like every read here.</param>
public sealed record HoldSnapshot(
    Guid HoldId,
    Guid SlotId,
    Guid PoolId,
    int Quantity,
    HoldStatus Status);

/// <summary>Outcome of a capacity change.</summary>
/// <param name="Applied">
/// Whether the new capacity was written. False means lowering it would have stranded units
/// already held or sold.
/// </param>
/// <param name="Capacity">Capacity after the call, or the unchanged capacity when refused.</param>
/// <param name="Held">Units inside an active hold.</param>
/// <param name="Sold">Units sold.</param>
public sealed record CapacityChange(bool Applied, int Capacity, int Held, int Sold)
{
    /// <summary>Units already spoken for, which capacity can never go below.</summary>
    public int Committed => Held + Sold;

    /// <summary>Units a buyer could still take.</summary>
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

    /// <summary>Gives up a hold and returns its units to the pool.</summary>
    /// <param name="holdId">The hold to release.</param>
    /// <param name="organizationId">
    /// The tenant that owns the hold, passed explicitly rather than read from the ambient tenant
    /// context. Two of the three callers — the provider webhook and the worker's reconciler — have
    /// no request and therefore no tenant, so an ambient read resolves to <c>Guid.Empty</c> and
    /// this statement silently matches nothing. The caller always has the owning order loaded,
    /// so it can say which organization it means.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// True when this call released it. False when it was not active — already released, already
    /// converted, already expired, or not this organization's.
    /// </returns>
    /// <remarks>
    /// Idempotent from the caller's point of view, and safe to race. The update is guarded by
    /// <c>WHERE Status = 'Active'</c>, so of two concurrent releases exactly one returns true and
    /// the units come back exactly once. Returning false is normal, not an error: a cart item
    /// removed just as the sweep expired it is the ordinary case.
    /// </remarks>
    Task<bool> ReleaseHoldAsync(
        Guid holdId,
        Guid organizationId,
        CancellationToken cancellationToken);

    /// <summary>Turns a hold into a sale, moving its units from held to sold.</summary>
    /// <param name="holdId">The hold to convert.</param>
    /// <param name="organizationId">
    /// The tenant that owns the hold. Explicit for the same reason as on
    /// <see cref="ReleaseHoldAsync"/>: the webhook and the reconciler have no ambient tenant, and
    /// an empty one made this statement refuse to convert a hold that was sitting there held for
    /// the very order being confirmed — which the callers then read as "the units are gone" and
    /// refunded a good payment.
    /// </param>
    /// <param name="asOf">
    /// The moment to judge expiry against. Checked inside the statement, so a hold that lapsed
    /// between the caller's check and this call cannot convert.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when this call converted it; false when it was not active, or had lapsed.</returns>
    /// <remarks>
    /// The expiry is re-tested here rather than trusted from the caller, because spec section 6
    /// requires that "a slow sweep never lets an expired hold convert". The sweep runs every 15
    /// seconds, so between it and the request there is always a window in which a lapsed hold is
    /// still <c>Active</c> in the table.
    /// </remarks>
    Task<bool> ConvertHoldAsync(
        Guid holdId,
        Guid organizationId,
        DateTimeOffset asOf,
        CancellationToken cancellationToken);

    /// <summary>Extends a hold once, to cover the payment step.</summary>
    /// <param name="holdId">The hold to extend.</param>
    /// <param name="expiresAt">The new expiry.</param>
    /// <param name="asOf">The moment to judge current expiry against.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// True when this call extended it. False when it was not active, had already lapsed, or had
    /// already been extended.
    /// </returns>
    /// <remarks>
    /// "Once" is enforced in the statement by requiring <c>ExtendedAt IS NULL</c>, not by the
    /// caller remembering. A client retrying checkout must not be able to extend repeatedly: that
    /// would let one basket withhold inventory from everyone else indefinitely.
    /// </remarks>
    Task<bool> ExtendHoldAsync(
        Guid holdId,
        DateTimeOffset expiresAt,
        DateTimeOffset asOf,
        CancellationToken cancellationToken);

    /// <summary>Expires a batch of lapsed holds and returns their units.</summary>
    /// <param name="asOf">Holds that expired at or before this instant are swept.</param>
    /// <param name="batchSize">Most holds to expire in one pass.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many holds this pass expired.</returns>
    /// <remarks>
    /// Runs across all tenants, because the worker has no tenant: expiry is not somebody's
    /// request. It is the one method here that deliberately omits the organization predicate, and
    /// it is served by the <c>(Status, ExpiresAt)</c> index for that reason (spec section 6).
    /// </remarks>
    Task<int> ExpireHoldsAsync(
        DateTimeOffset asOf,
        int batchSize,
        CancellationToken cancellationToken);

    /// <summary>Reads a hold's identifying details.</summary>
    /// <param name="holdId">The hold.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The hold's slot, pool and quantity, or null when it does not exist here.</returns>
    /// <remarks>
    /// Used to find which slot's cached availability to evict after a transition. Deliberately
    /// not used to decide whether a transition may proceed — that judgement belongs in the
    /// guarded statement, where it cannot be raced.
    /// </remarks>
    /// <summary>Returns sold units to the pool they came from, for a refund or an exchange.</summary>
    /// <param name="holdId">The hold on the order line the units were sold on.</param>
    /// <param name="organizationId">The tenant that owns it, passed explicitly (ADR 0007).</param>
    /// <param name="quantity">How many units to return. Must be greater than zero.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the units were returned; false when the pool had fewer sold than that.</returns>
    /// <remarks>
    /// One conditional UPDATE guarded by <c>Sold &gt;= @Quantity</c>, for the same reason every
    /// other counter movement is (invariant 1): two refunds of the same ticket processed at once
    /// must not credit the pool twice, and a read-then-write cannot promise that. Returning
    /// false means the caller's view of what was sold is stale, which is a state conflict rather
    /// than an error.
    /// </remarks>
    Task<bool> ReturnSoldUnitsAsync(
        Guid holdId,
        Guid organizationId,
        int quantity,
        CancellationToken cancellationToken);

    Task<HoldSnapshot?> FindHoldAsync(
        Guid holdId,
        Guid organizationId,
        CancellationToken cancellationToken);

    /// <summary>Reserves some of a slot's units for one channel.</summary>
    /// <param name="poolId">Id to use if the allotment row has to be created.</param>
    /// <param name="slotId">The slot.</param>
    /// <param name="channelId">The channel the units are reserved for.</param>
    /// <param name="units">How many units the channel should have in total.</param>
    /// <param name="allowsSharedFallback">
    /// Whether sales through this channel may draw from the shared pool once the allotment runs
    /// out.
    /// </param>
    /// <param name="releaseAt">When unsold units return to the shared pool, or null to keep them.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The outcome, saying which side refused when it did not apply.</returns>
    /// <remarks>
    /// Allotted units are carved out of the shared pool rather than added to it, so reserving
    /// units for a partner never changes the slot's total capacity. Both sides move in one
    /// transaction.
    /// </remarks>
    Task<AllotmentChange> SetAllotmentAsync(
        Guid poolId,
        Guid slotId,
        Guid channelId,
        int units,
        bool allowsSharedFallback,
        DateTimeOffset? releaseAt,
        CancellationToken cancellationToken);

    /// <summary>Returns unsold allotment units to their shared pools.</summary>
    /// <param name="asOf">Allotments whose release time has passed are released.</param>
    /// <param name="batchSize">Most allotments to release in one pass.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many allotments this pass released.</returns>
    /// <remarks>
    /// Only the unsold remainder moves, so a release never takes units from a basket a buyer is
    /// part-way through. Cross-tenant, like the expiry sweep.
    /// </remarks>
    Task<int> ReleaseDueAllotmentsAsync(
        DateTimeOffset asOf,
        int batchSize,
        CancellationToken cancellationToken);

    /// <summary>Changes a pool's capacity, refusing to drop it below what is committed.</summary>
    /// <param name="poolId">The pool to resize.</param>
    /// <param name="capacity">The new capacity.</param>
    /// <param name="audit">
    /// The audit row to write in the same transaction. A capacity change is a sensitive action
    /// (CLAUDE.md invariant 9), and writing it separately would let a crash leave the change with
    /// no record of who made it.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The outcome, or null when no such pool exists. When
    /// <see cref="CapacityChange.Applied"/> is false the counters describe what is committed, so
    /// the caller can tell the admin how many units are already spoken for.
    /// </returns>
    /// <remarks>
    /// Raising capacity always succeeds. Lowering it runs the same shape of conditional update as
    /// a hold (spec section 6): it fails if <c>Held + Sold</c> would exceed the new capacity,
    /// rather than writing a value that breaks <c>CK_Inventory_Bounds</c> or, worse, one that
    /// silently cancels somebody's sale.
    /// </remarks>
    Task<CapacityChange?> SetCapacityAsync(
        Guid poolId,
        int capacity,
        AuditEntry audit,
        CancellationToken cancellationToken);

    /// <summary>
    /// Turns a hold into a sale like <see cref="ConvertHoldAsync"/>, inside the transaction the unit of
    /// work has open, so that it commits with whatever else is in it.
    /// </summary>
    /// <param name="holdId">The hold.</param>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="asOf">The hold must not have expired by then.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the units were sold.</returns>
    Task<bool> ConvertHoldInTransactionAsync(
        Guid holdId,
        Guid organizationId,
        DateTimeOffset asOf,
        CancellationToken cancellationToken);

    /// <summary>
    /// Releases a hold like <see cref="ReleaseHoldAsync"/>, inside the transaction the unit of work has
    /// open.
    /// </summary>
    /// <param name="holdId">The hold.</param>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it was active until now.</returns>
    Task<bool> ReleaseHoldInTransactionAsync(
        Guid holdId,
        Guid organizationId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns sold units like <see cref="ReturnSoldUnitsAsync"/>, inside the transaction the unit of work
    /// has open. A unit is then never back on sale while its ticket is still valid.
    /// </summary>
    /// <param name="holdId">The hold on the order line the units were sold on.</param>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="quantity">How many units to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the units were returned.</returns>
    Task<bool> ReturnSoldUnitsInTransactionAsync(
        Guid holdId,
        Guid organizationId,
        int quantity,
        CancellationToken cancellationToken);
}
