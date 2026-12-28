using Ticketing.Domain.Common;

namespace Ticketing.Domain.Inventory;

/// <summary>Lifecycle of a <see cref="Hold"/> (docs/design/phase1.md section 6).</summary>
/// <remarks>
/// Only <see cref="Active"/> has outgoing transitions, and all three are terminal. That is what
/// makes "a hold can never be released twice or released after it converted" expressible as a
/// single guarded update.
/// </remarks>
public enum HoldStatus
{
    /// <summary>Holding units. Counts towards the pool's <c>Held</c>.</summary>
    Active = 1,

    /// <summary>Paid for. The units moved from <c>Held</c> to <c>Sold</c>.</summary>
    Converted = 2,

    /// <summary>Given up deliberately. The units returned to available.</summary>
    Released = 3,

    /// <summary>Timed out. The units returned to available.</summary>
    Expired = 4,
}

/// <summary>
/// A claim on some of a slot's units for a short time, so a buyer can finish paying without
/// losing them (docs/design/phase1.md section 6).
/// </summary>
/// <remarks>
/// <para>
/// Like <see cref="InventoryPool"/>, this aggregate has no state-changing methods. A transition
/// has to update the hold and the pool's counters together, atomically, or a crash between the
/// two leaves units stranded — held by nothing, releasable by nobody. That belongs in one SQL
/// statement pair inside one transaction, which is <c>IInventoryRepository</c>'s job.
/// </para>
/// <para>
/// What this type contributes is the shape and the creation rules. <see cref="CanConvert"/> is
/// the one piece of judgement that lives here, because "is this hold still convertible" is asked
/// by checkout before it tries, and the answer is a domain rule rather than a query.
/// </para>
/// </remarks>
public sealed class Hold : Entity
{
    /// <summary>Minutes a hold lasts unless the product says otherwise.</summary>
    /// <remarks>
    /// Spec section 6: "Default hold time is 10 minutes, configurable per product." The
    /// per-product override is not yet modelled, so this is the duration every hold gets.
    /// </remarks>
    public const int DefaultHoldMinutes = 10;

    /// <summary>How long a hold lasts once checkout has extended it, in minutes.</summary>
    /// <remarks>Spec section 6: starting checkout "extends it once, to 15 minutes".</remarks>
    public const int CheckoutHoldMinutes = 15;

    private Hold(
        Guid id,
        Guid organizationId,
        Guid poolId,
        Guid slotId,
        Guid ticketTypeId,
        int quantity,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt) : base(id)
    {
        OrganizationId = organizationId;
        PoolId = poolId;
        SlotId = slotId;
        TicketTypeId = ticketTypeId;
        Quantity = quantity;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
        Status = HoldStatus.Active;
    }

    private Hold()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The pool the units were taken from.</summary>
    public Guid PoolId { get; private set; }

    /// <summary>
    /// The slot being held. Denormalised from the pool so reads by slot need no join.
    /// </summary>
    public Guid SlotId { get; private set; }

    /// <summary>Which admission category is being held, for pricing and issuance.</summary>
    public Guid TicketTypeId { get; private set; }

    /// <summary>How many units are held.</summary>
    public int Quantity { get; private set; }

    /// <summary>Current lifecycle state.</summary>
    public HoldStatus Status { get; private set; }

    /// <summary>When the hold was placed, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When the hold stops protecting its units, in UTC.</summary>
    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>When checkout extended this hold, or null if it never has been.</summary>
    /// <remarks>
    /// Spec section 6 allows starting checkout to extend a hold "once, to 15 minutes, to cover
    /// the payment step". Recording when it happened is what makes "once" enforceable: the
    /// extension statement requires this to be null, so a client that calls checkout repeatedly
    /// cannot hold inventory indefinitely. Without it, a retry loop becomes an inventory
    /// denial-of-service that looks like ordinary traffic.
    /// </remarks>
    public DateTimeOffset? ExtendedAt { get; private set; }

    /// <summary>Places a hold on units already secured by the conditional update.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="poolId">The pool the units came from. Must not be empty.</param>
    /// <param name="slotId">The slot being held. Must not be empty.</param>
    /// <param name="ticketTypeId">The admission category. Must not be empty.</param>
    /// <param name="quantity">Units held. Must be greater than zero.</param>
    /// <param name="createdAt">When the hold is placed.</param>
    /// <param name="expiresAt">
    /// When it lapses. Must be after <paramref name="createdAt"/>: a hold that has already
    /// expired protects nothing and would be swept before the buyer saw it.
    /// </param>
    /// <returns>The hold, or a validation error.</returns>
    public static Result<Hold> Place(
        Guid organizationId,
        Guid poolId,
        Guid slotId,
        Guid ticketTypeId,
        int quantity,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<Hold>.Failure(InventoryErrors.OrganizationRequired);
        }

        if (poolId == Guid.Empty || slotId == Guid.Empty)
        {
            return Result<Hold>.Failure(InventoryErrors.SlotRequired);
        }

        if (ticketTypeId == Guid.Empty)
        {
            return Result<Hold>.Failure(InventoryErrors.TicketTypeRequired);
        }

        if (quantity <= 0)
        {
            return Result<Hold>.Failure(InventoryErrors.QuantityInvalid);
        }

        if (expiresAt <= createdAt)
        {
            return Result<Hold>.Failure(InventoryErrors.ExpiryInvalid);
        }

        return Result<Hold>.Success(new Hold(
            RoutedId.CreateBeside(slotId),
            organizationId,
            poolId,
            slotId,
            ticketTypeId,
            quantity,
            createdAt.ToUniversalTime(),
            expiresAt.ToUniversalTime()));
    }

    /// <summary>Whether this hold may still be converted into a sale.</summary>
    /// <param name="asOf">The moment to judge against.</param>
    /// <returns>True when the hold is active and has not lapsed.</returns>
    /// <remarks>
    /// Checkout asks this before attempting the conversion, because the sweep runs every 15
    /// seconds and a hold that lapsed 3 seconds ago is still <c>Active</c> in the table. The
    /// conversion statement repeats the expiry check in SQL regardless — this is the early,
    /// friendly answer, not the authority (spec section 6).
    /// </remarks>
    public bool CanConvert(DateTimeOffset asOf) => Status == HoldStatus.Active && asOf < ExpiresAt;
}

/// <summary>Error codes raised by the inventory module.</summary>
public static class InventoryErrors
{
    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "INVENTORY_ORGANIZATION_REQUIRED",
        "Inventory must belong to an organization.");

    /// <summary>No owning slot was supplied.</summary>
    public static readonly Error SlotRequired = new(
        "INVENTORY_SLOT_REQUIRED",
        "Inventory must belong to a slot.");

    /// <summary>No ticket type was supplied.</summary>
    public static readonly Error TicketTypeRequired = new(
        "INVENTORY_TICKET_TYPE_REQUIRED",
        "A hold must name the ticket type being held.");

    /// <summary>Capacity was negative.</summary>
    public static readonly Error CapacityNegative = new(
        "INVENTORY_CAPACITY_NEGATIVE",
        "Capacity must not be negative.");

    /// <summary>The requested quantity was zero or negative.</summary>
    public static readonly Error QuantityInvalid = new(
        "INVENTORY_QUANTITY_INVALID",
        "Quantity must be greater than zero.");

    /// <summary>The hold would have expired at or before it was created.</summary>
    public static readonly Error ExpiryInvalid = new(
        "INVENTORY_EXPIRY_INVALID",
        "A hold must expire after it is placed.");

    /// <summary>
    /// Not enough units remain. The one error a caller under contention should expect.
    /// </summary>
    public static readonly Error Insufficient = new(
        "INVENTORY_INSUFFICIENT",
        "Not enough inventory remains for that quantity.");

    /// <summary>The hold could not be converted: not active, or already lapsed.</summary>
    public static readonly Error HoldNotConvertible = new(
        "INVENTORY_HOLD_NOT_CONVERTIBLE",
        "That hold is no longer active, so it cannot be converted into a sale.");

    /// <summary>The hold could not be extended: not active, lapsed, or already extended once.</summary>
    public static readonly Error HoldNotExtendable = new(
        "INVENTORY_HOLD_NOT_EXTENDABLE",
        "That hold cannot be extended: it has lapsed, is no longer active, or has already been extended.");

    /// <summary>The slot is not inside its sales window.</summary>
    public static readonly Error NotOnSale = new(
        "INVENTORY_NOT_ON_SALE",
        "That slot is not currently on sale.");

    /// <summary>The quantity broke the ticket type's per-order limits.</summary>
    public static readonly Error QuantityOutsideTicketTypeLimits = new(
        "INVENTORY_QUANTITY_OUTSIDE_LIMITS",
        "That quantity is outside the per-order limits for this ticket type.");

    /// <summary>Lowering capacity would have stranded units already held or sold.</summary>
    public static readonly Error CapacityBelowCommitted = new(
        "INVENTORY_CAPACITY_BELOW_COMMITTED",
        "Capacity cannot be lower than the units already held or sold for this slot.");

    /// <summary>Fallback or a release time was configured on the shared pool.</summary>
    public static readonly Error AllotmentSettingsOnSharedPool = new(
        "INVENTORY_ALLOTMENT_SETTINGS_ON_SHARED_POOL",
        "Shared fallback and release time apply only to a channel's allotment.");

    /// <summary>The shared pool did not have enough uncommitted units to allot.</summary>
    public static readonly Error AllotmentExceedsShared = new(
        "INVENTORY_ALLOTMENT_EXCEEDS_SHARED",
        "The shared pool does not have that many uncommitted units to reserve for a channel.");

    /// <summary>Reducing an allotment below what the channel already committed.</summary>
    public static readonly Error AllotmentBelowCommitted = new(
        "INVENTORY_ALLOTMENT_BELOW_COMMITTED",
        "An allotment cannot be reduced below the units that channel has already held or sold.");

    /// <summary>No pool exists for that slot and channel.</summary>
    public static readonly Error PoolNotFound = new(
        "INVENTORY_POOL_NOT_FOUND",
        "No inventory pool exists for that slot.");
}
