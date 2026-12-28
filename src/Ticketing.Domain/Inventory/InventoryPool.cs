using Ticketing.Domain.Common;

namespace Ticketing.Domain.Inventory;

/// <summary>
/// The units of one slot that may be sold, and how many of them are currently spoken for
/// (docs/design/phase1.md section 6).
/// </summary>
/// <remarks>
/// <para>
/// A slot has one shared pool, where <see cref="ChannelId"/> is null, and optionally a dedicated
/// pool per channel for allotments.
/// </para>
/// <para>
/// <strong>This aggregate deliberately cannot change its own counters.</strong> There is no
/// <c>Hold()</c>, no <c>Release()</c> and no <c>SetCapacity()</c>, because invariant 1 says
/// inventory changes only through a single conditional SQL statement that checks and writes in
/// one step. A method here would be a read-check-write in C#: correct in a unit test, and wrong
/// the moment two buyers arrive at once. <c>IInventoryRepository</c> owns every counter change.
/// </para>
/// <para>
/// The mapping enforces that rather than trusting this comment. <c>Capacity</c>, <c>Held</c> and
/// <c>Sold</c> are configured so EF Core writes them on insert and never on update, so even a
/// future <c>SaveChanges</c> that has a stale pool tracked cannot push a counter back.
/// </para>
/// </remarks>
public sealed class InventoryPool : Entity
{
    private InventoryPool(
        Guid id,
        Guid organizationId,
        Guid slotId,
        Guid? channelId,
        int capacity,
        bool allowsSharedFallback,
        DateTimeOffset? releaseAt) : base(id)
    {
        OrganizationId = organizationId;
        SlotId = slotId;
        ChannelId = channelId;
        Capacity = capacity;
        AllowsSharedFallback = allowsSharedFallback;
        ReleaseAt = releaseAt;
        Held = 0;
        Sold = 0;
    }

    private InventoryPool()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The slot these units belong to.</summary>
    public Guid SlotId { get; private set; }

    /// <summary>
    /// The channel this pool is reserved for, or null for the slot's shared pool.
    /// </summary>
    /// <remarks>
    /// Nullable rather than two entity types: a dedicated allotment and the shared pool obey
    /// exactly the same counter rules, and the hold statement must not care which it is holding
    /// against. Channels themselves arrive in M6; until then this is null on every row.
    /// </remarks>
    public Guid? ChannelId { get; private set; }

    /// <summary>Units that exist to be sold.</summary>
    public int Capacity { get; private set; }

    /// <summary>Units currently inside an active hold.</summary>
    public int Held { get; private set; }

    /// <summary>Units sold.</summary>
    public int Sold { get; private set; }

    /// <summary>
    /// Whether a sale through this channel may fall back to the slot's shared pool once this
    /// allotment is exhausted (spec section 6).
    /// </summary>
    /// <remarks>
    /// Always false on the shared pool, which has nothing to fall back to. The distinction is a
    /// commercial one, not a technical one: an allotment without fallback is a hard cap on what a
    /// partner may sell, and one with fallback is a guaranteed minimum they can exceed.
    /// </remarks>
    public bool AllowsSharedFallback { get; private set; }

    /// <summary>
    /// When unsold units return to the shared pool, or null to hold them until the slot runs.
    /// </summary>
    /// <remarks>
    /// Typically some hours before the slot, so units a partner never sold can still be sold
    /// directly. Only meaningful on a channel pool.
    /// </remarks>
    public DateTimeOffset? ReleaseAt { get; private set; }

    /// <summary>Whether this is a channel's dedicated allotment rather than the shared pool.</summary>
    public bool IsAllotment => ChannelId is not null;

    /// <summary>Units a buyer could still take.</summary>
    /// <remarks>
    /// Advisory whenever it is read outside the hold statement. By the time a caller acts on this
    /// number another buyer may have taken the last unit, which is why the conditional update is
    /// the only authority (spec section 6, "a displayed count is advisory").
    /// </remarks>
    public int Available => Capacity - Held - Sold;

    /// <summary>Opens a pool for a slot.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="slotId">The slot the units belong to. Must not be empty.</param>
    /// <param name="capacity">Units to open with. Must not be negative.</param>
    /// <param name="channelId">The channel this pool is reserved for, or null for shared.</param>
    /// <returns>The pool, or a validation error.</returns>
    /// <remarks>
    /// Zero capacity is allowed. A slot that exists but is not yet on sale is a real state, and
    /// refusing it here would force callers to delay creating the pool, which is worse: a slot
    /// with no pool at all fails at hold time with a confusing error instead of an honest
    /// "sold out".
    /// </remarks>
    public static Result<InventoryPool> Open(
        Guid organizationId,
        Guid slotId,
        int capacity,
        Guid? channelId = null,
        bool allowsSharedFallback = false,
        DateTimeOffset? releaseAt = null)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<InventoryPool>.Failure(InventoryErrors.OrganizationRequired);
        }

        if (slotId == Guid.Empty)
        {
            return Result<InventoryPool>.Failure(InventoryErrors.SlotRequired);
        }

        if (capacity < 0)
        {
            return Result<InventoryPool>.Failure(InventoryErrors.CapacityNegative);
        }

        if (channelId is null && (allowsSharedFallback || releaseAt is not null))
        {
            // The shared pool has nothing to fall back to and nowhere to release units to.
            // Accepting these silently would leave a row whose configuration implies behaviour
            // that can never happen.
            return Result<InventoryPool>.Failure(InventoryErrors.AllotmentSettingsOnSharedPool);
        }

        return Result<InventoryPool>.Success(new InventoryPool(
            RoutedId.CreateBeside(slotId),
            organizationId,
            slotId,
            channelId,
            capacity,
            allowsSharedFallback,
            releaseAt?.ToUniversalTime()));
    }
}
