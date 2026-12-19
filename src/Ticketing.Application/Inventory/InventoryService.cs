using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;

namespace Ticketing.Application.Inventory;

/// <summary>Placing and reading holds on a slot's inventory (spec section 6).</summary>
/// <param name="inventory">The conditional-SQL inventory repository.</param>
/// <param name="slots">Slot persistence, to confirm the slot exists before holding against it.</param>
/// <param name="products">Product persistence, for the product's configured hold duration.</param>
/// <param name="ticketTypes">Ticket type persistence, for per-order quantity limits.</param>
/// <param name="availability">Short-lived cache in front of availability reads.</param>
/// <param name="currentActor">Who is acting, recorded on a capacity change.</param>
/// <remarks>
/// Note the absence of <c>IAuditLog</c> and <c>IUnitOfWork</c>. A capacity change writes its own
/// audit row inside the same SQL transaction as the change, because two separate writes would let
/// a crash leave the capacity altered with nothing recording who altered it (invariant 9).
/// </remarks>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">The clock, for the hold's expiry.</param>
public sealed class InventoryService(
    IInventoryRepository inventory,
    ISlotRepository slots,
    IProductRepository products,
    ITicketTypeRepository ticketTypes,
    IAvailabilityCache availability,
    ICurrentActor currentActor,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Holds units of a slot for a short time.</summary>
    /// <param name="slotId">The slot to hold against.</param>
    /// <param name="request">The ticket type and quantity.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The hold, or <see cref="InventoryErrors.Insufficient"/> when the units were not there.
    /// </returns>
    /// <remarks>
    /// Note what this method does <em>not</em> do: it never reads the pool's counters to decide
    /// whether the hold will fit. It builds the hold and lets the conditional update rule on it.
    /// Checking first would be both slower and wrong — the answer would be stale before it was
    /// read (CLAUDE.md invariant 1).
    ///
    /// Sales windows, per-order quantity limits and per-customer limits are checked ahead of the
    /// hold statement per spec section 6; those arrive with the capacity-rules slice.
    /// </remarks>
    public async Task<Result<HoldResponse>> PlaceHoldAsync(
        Guid slotId,
        PlaceHoldRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var slot = await slots.GetAsync(slotId, cancellationToken).ConfigureAwait(false);
        if (slot is null)
        {
            return Result<HoldResponse>.Failure(SlotErrors.NotFound);
        }

        var now = timeProvider.GetUtcNow();

        // Spec section 6: sales windows and per-order quantity limits are checked *before* the
        // hold statement runs. Doing it after would take the units and then give them back, which
        // under contention means a buyer who was never eligible can still deny someone else the
        // last seat for the duration of the round trip.
        if (!slot.IsOnSale(now))
        {
            return Result<HoldResponse>.Failure(slot.Status == SlotStatus.Cancelled
                ? SlotErrors.CancelledIsReadOnly
                : InventoryErrors.NotOnSale);
        }

        var ticketType = await ticketTypes
            .GetAsync(slot.ProductId, request.TicketTypeId, cancellationToken)
            .ConfigureAwait(false);

        if (ticketType is null)
        {
            return Result<HoldResponse>.Failure(TicketTypeErrors.NotFound);
        }

        if (!ticketType.IsActive)
        {
            // Deactivated means withdrawn from sale. It still exists so past orders resolve.
            return Result<HoldResponse>.Failure(TicketTypeErrors.NotFound);
        }

        if (request.Quantity < ticketType.MinPerOrder || request.Quantity > ticketType.MaxPerOrder)
        {
            return Result<HoldResponse>.Failure(InventoryErrors.QuantityOutsideTicketTypeLimits);
        }

        // Channels arrive in M6, so every hold draws from the shared pool for now. The lookup is
        // for the pool's id, not its counters: the counters it reports are already stale.
        var pool = await inventory
            .FindPoolAsync(slotId, channelId: null, cancellationToken)
            .ConfigureAwait(false);

        if (pool is null)
        {
            return Result<HoldResponse>.Failure(InventoryErrors.PoolNotFound);
        }

        // The owning product decides how long the hold lasts (spec section 6). A product that has
        // vanished between the slot and here would be a referential fault, so fall back to the
        // default rather than refusing a sale over it.
        var product = await products
            .GetAsync(slot.ProductId, cancellationToken)
            .ConfigureAwait(false);

        var holdMinutes = product?.HoldMinutes ?? Product.DefaultHoldMinutes;

        var hold = Hold.Place(
            tenantContext.OrganizationId,
            pool.PoolId,
            slotId,
            request.TicketTypeId,
            request.Quantity,
            now,
            now.AddMinutes(holdMinutes));

        if (hold.IsFailure)
        {
            return Result<HoldResponse>.Failure(hold.Error);
        }

        var placement = await inventory
            .PlaceHoldAsync(hold.Value, cancellationToken)
            .ConfigureAwait(false);

        if (placement is null)
        {
            // The expected answer when someone else got there first, not an exception.
            return Result<HoldResponse>.Failure(InventoryErrors.Insufficient);
        }

        // Spec section 6: every inventory change evicts the key. A slot selling out is the change
        // buyers most need to see, and waiting out the TTL would keep offering units that are
        // gone.
        await availability.EvictAsync(slotId, cancellationToken).ConfigureAwait(false);

        return Result<HoldResponse>.Success(new HoldResponse(
            placement.HoldId,
            slotId,
            request.TicketTypeId,
            request.Quantity,
            HoldStatus.Active,
            hold.Value.ExpiresAt,
            placement.Remaining));
    }

    /// <summary>Gives up a hold, returning its units.</summary>
    /// <param name="holdId">The hold to release.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Success whether or not this call was the one that released it.</returns>
    /// <remarks>
    /// Deliberately succeeds when the hold was already gone. Removing a cart item that the sweep
    /// expired a second earlier is not a client error, and reporting one would make every
    /// well-behaved client handle a failure that means "the thing you wanted is already true".
    /// </remarks>
    public async Task<Result> ReleaseHoldAsync(Guid holdId, CancellationToken cancellationToken)
    {
        var hold = await inventory.FindHoldAsync(holdId, cancellationToken).ConfigureAwait(false);

        await inventory.ReleaseHoldAsync(holdId, cancellationToken).ConfigureAwait(false);

        if (hold is not null)
        {
            await availability.EvictAsync(hold.SlotId, cancellationToken).ConfigureAwait(false);
        }

        return Result.Success();
    }

    /// <summary>Turns a hold into a sale.</summary>
    /// <param name="holdId">The hold to convert.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// Success, or <see cref="InventoryErrors.HoldNotConvertible"/> when it had lapsed or was no
    /// longer active.
    /// </returns>
    /// <remarks>
    /// Unlike release, failure here matters: the caller is about to take money, and must not be
    /// told a sale succeeded when the units are gone. Called by checkout in M4.
    /// </remarks>
    public async Task<Result> ConvertHoldAsync(Guid holdId, CancellationToken cancellationToken)
    {
        var hold = await inventory.FindHoldAsync(holdId, cancellationToken).ConfigureAwait(false);

        var converted = await inventory
            .ConvertHoldAsync(holdId, timeProvider.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

        if (converted && hold is not null)
        {
            // Held and Sold both moved, so the cached snapshot is wrong even though Available did
            // not change. A client reading Held to show "2 in other baskets" would be misled.
            await availability.EvictAsync(hold.SlotId, cancellationToken).ConfigureAwait(false);
        }

        return converted ? Result.Success() : Result.Failure(InventoryErrors.HoldNotConvertible);
    }

    /// <summary>Extends a hold once, to cover the payment step.</summary>
    /// <param name="holdId">The hold to extend.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// Success, or <see cref="InventoryErrors.HoldNotExtendable"/> when it had lapsed, was not
    /// active, or had already been extended.
    /// </returns>
    public async Task<Result> ExtendHoldForCheckoutAsync(
        Guid holdId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        var extended = await inventory
            .ExtendHoldAsync(holdId, now.AddMinutes(Hold.CheckoutHoldMinutes), now, cancellationToken)
            .ConfigureAwait(false);

        return extended ? Result.Success() : Result.Failure(InventoryErrors.HoldNotExtendable);
    }

    /// <summary>Changes how many units of a slot exist.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="request">The new capacity.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The slot's counts after the change, or
    /// <see cref="InventoryErrors.CapacityBelowCommitted"/> when lowering it would strand units
    /// already held or sold.
    /// </returns>
    /// <remarks>
    /// Raising capacity always succeeds. Lowering is refused rather than partially applied,
    /// because the alternative is cancelling somebody's confirmed sale to satisfy an admin's
    /// typo. The error carries how many units are committed so the admin can see what is in the
    /// way (spec section 6).
    ///
    /// Audited in the same transaction as the change, per invariant 9.
    /// </remarks>
    public async Task<Result<AvailabilityResponse>> SetCapacityAsync(
        Guid slotId,
        SetCapacityRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Capacity < 0)
        {
            return Result<AvailabilityResponse>.Failure(InventoryErrors.CapacityNegative);
        }

        var pool = await inventory
            .FindPoolAsync(slotId, channelId: null, cancellationToken)
            .ConfigureAwait(false);

        if (pool is null)
        {
            return Result<AvailabilityResponse>.Failure(InventoryErrors.PoolNotFound);
        }

        var audit = AuditEntry.Record(
            tenantContext.OrganizationId,
            currentActor.ActorId,
            nameof(InventoryPool),
            slotId.ToString(),
            "CapacityChanged",
            timeProvider.GetUtcNow(),
            before: $$"""{"capacity":{{pool.Capacity}}}""",
            after: $$"""{"capacity":{{request.Capacity}}}""");

        if (audit.IsFailure)
        {
            return Result<AvailabilityResponse>.Failure(audit.Error);
        }

        var change = await inventory
            .SetCapacityAsync(pool.PoolId, request.Capacity, audit.Value, cancellationToken)
            .ConfigureAwait(false);

        if (change is null)
        {
            return Result<AvailabilityResponse>.Failure(InventoryErrors.PoolNotFound);
        }

        if (!change.Applied)
        {
            return Result<AvailabilityResponse>.Failure(InventoryErrors.CapacityBelowCommitted);
        }

        await availability.EvictAsync(slotId, cancellationToken).ConfigureAwait(false);

        return Result<AvailabilityResponse>.Success(new AvailabilityResponse(
            slotId,
            change.Capacity,
            change.Held,
            change.Sold,
            change.Available));
    }

    /// <summary>Reads a slot's advisory availability.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The counts, or <see cref="InventoryErrors.PoolNotFound"/>.</returns>
    /// <remarks>
    /// Advisory by design (spec section 6): "a buyer who sees '2 left' may still get 409, and
    /// clients must handle that". Redis caching with a 2-second TTL arrives with the
    /// availability slice; this reads SQL every time for now.
    /// </remarks>
    public async Task<Result<AvailabilityResponse>> GetAvailabilityAsync(
        Guid slotId,
        CancellationToken cancellationToken)
    {
        var cached = await availability.GetAsync(slotId, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            return Result<AvailabilityResponse>.Success(cached);
        }

        var pool = await inventory
            .FindPoolAsync(slotId, channelId: null, cancellationToken)
            .ConfigureAwait(false);

        if (pool is null)
        {
            // Deliberately not cached. A missing pool is a provisioning fault that someone is
            // probably about to fix, and caching the absence would keep reporting 404 for two
            // seconds after they had.
            return Result<AvailabilityResponse>.Failure(InventoryErrors.PoolNotFound);
        }

        var response = new AvailabilityResponse(
            slotId,
            pool.Capacity,
            pool.Held,
            pool.Sold,
            pool.Available);

        await availability.SetAsync(response, cancellationToken).ConfigureAwait(false);

        return Result<AvailabilityResponse>.Success(response);
    }
}
