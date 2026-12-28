using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Channels;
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
/// <param name="channelGuard">The Channels module's answer to what this channel may sell.</param>
/// <param name="metrics">Business metrics (spec section 13).</param>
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
    IChannelGuard channelGuard,
    TicketingMetrics metrics,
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
            metrics.HoldRefused(
                slot.Status == SlotStatus.Cancelled ? "slot_cancelled" : "not_on_sale");

            return Result<HoldResponse>.Failure(slot.Status == SlotStatus.Cancelled
                ? SlotErrors.CancelledIsReadOnly
                : InventoryErrors.NotOnSale);
        }

        // The channel's own restrictions, checked here for the same reason and in the same place
        // as the slot's: before any units move (spec section 8). A suspended channel is not
        // refused here — suspension stops new carts, and by this point the buyer already has one.
        var policy = await channelGuard
            .ResolveAsync(tenantContext.OrganizationId, tenantContext.ChannelId, cancellationToken)
            .ConfigureAwait(false);

        if (policy.IsFailure)
        {
            return Result<HoldResponse>.Failure(policy.Error);
        }

        var maySell = channelGuard.MaySellSlot(policy.Value, slot.ProductId, slot.StartsAt, now);
        if (maySell.IsFailure)
        {
            metrics.HoldRefused("channel_rules");

            return Result<HoldResponse>.Failure(maySell.Error);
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

        // Which pools this caller may draw from, in order. The channel comes from the token, never
        // the request (invariant 7), so a client cannot sell from a partner's allotment by asking.
        var pools = await ResolvePoolsAsync(slotId, cancellationToken).ConfigureAwait(false);
        if (pools.Count == 0)
        {
            return Result<HoldResponse>.Failure(InventoryErrors.PoolNotFound);
        }

        // The owning product decides how long the hold lasts (spec section 6). A product that has
        // vanished between the slot and here would be a referential fault, so fall back to the
        // default rather than refusing a sale over it.
        var product = await products
            .GetAsync(slot.ProductId, cancellationToken)
            .ConfigureAwait(false);

        // The channel may shorten or lengthen it within the same 60-minute ceiling the product
        // obeys (spec section 8): a box office wants a short hold because the buyer is standing
        // there, a partner filling in a long booking form wants longer. The ceiling is enforced
        // by Channel itself, so no configuration reaching here can exceed it.
        var holdMinutes = policy.Value?.HoldMinutesOverride
            ?? product?.HoldMinutes
            ?? Product.DefaultHoldMinutes;

        // Try each pool in turn: the channel's own allotment first, then the shared pool if the
        // allotment permits fallback. One statement per pool, each atomic -- never a read of both
        // followed by a decision, which is the shape that oversells.
        HoldPlacement? placement = null;
        Hold? placed = null;

        foreach (var candidate in pools)
        {
            var hold = Hold.Place(
                tenantContext.OrganizationId,
                candidate,
                slotId,
                request.TicketTypeId,
                request.Quantity,
                now,
                now.AddMinutes(holdMinutes));

            if (hold.IsFailure)
            {
                return Result<HoldResponse>.Failure(hold.Error);
            }

            placement = await inventory
                .PlaceHoldAsync(hold.Value, cancellationToken)
                .ConfigureAwait(false);

            if (placement is not null)
            {
                placed = hold.Value;
                break;
            }
        }

        if (placement is null || placed is null)
        {
            // Every pool refused. The expected answer when someone else got there first, or when
            // an allotment is exhausted and has no fallback -- not an exception.
            //
            // Counted, because the ratio of this to holds.placed is the sold-out rate spec
            // section 13 asks for, and it is the number that says whether capacity or pricing
            // needs looking at.
            metrics.HoldRefused("insufficient");

            return Result<HoldResponse>.Failure(InventoryErrors.Insufficient);
        }

        // Spec section 6: every inventory change evicts the key. A slot selling out is the change
        // buyers most need to see, and waiting out the TTL would keep offering units that are
        // gone.
        await availability.EvictAsync(slotId, cancellationToken).ConfigureAwait(false);

        metrics.HoldPlaced(request.Quantity);

        return Result<HoldResponse>.Success(new HoldResponse(
            placement.HoldId,
            slotId,
            request.TicketTypeId,
            request.Quantity,
            HoldStatus.Active,
            placed.ExpiresAt,
            placement.Remaining));
    }

    /// <summary>
    /// The pools this caller may draw from, in the order they should be tried.
    /// </summary>
    /// <remarks>
    /// Spec section 6: "A sale draws from the channel's own pool first, then from the shared pool
    /// if the allotment allows fallback." A caller with no channel -- direct sales, the box office
    /// -- sees only the shared pool and can never reach a partner's reserved units.
    ///
    /// A channel with no allotment on this slot falls through to shared. That is the common case:
    /// most channels sell most slots without any units reserved for them, and requiring an
    /// allotment row per channel per slot would mean thousands of rows saying "no special
    /// arrangement".
    /// </remarks>
    private async Task<IReadOnlyList<Guid>> ResolvePoolsAsync(
        Guid slotId,
        CancellationToken cancellationToken)
    {
        var shared = await inventory
            .FindPoolAsync(slotId, channelId: null, cancellationToken)
            .ConfigureAwait(false);

        if (tenantContext.ChannelId is not { } channelId)
        {
            return shared is null ? [] : [shared.PoolId];
        }

        var allotment = await inventory
            .FindPoolAsync(slotId, channelId, cancellationToken)
            .ConfigureAwait(false);

        if (allotment is null)
        {
            return shared is null ? [] : [shared.PoolId];
        }

        return allotment.AllowsSharedFallback && shared is not null
            ? [allotment.PoolId, shared.PoolId]
            : [allotment.PoolId];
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
        var hold = await inventory
            .FindHoldAsync(holdId, tenantContext.OrganizationId, cancellationToken)
            .ConfigureAwait(false);

        await inventory
            .ReleaseHoldAsync(holdId, tenantContext.OrganizationId, cancellationToken)
            .ConfigureAwait(false);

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
        var hold = await inventory
            .FindHoldAsync(holdId, tenantContext.OrganizationId, cancellationToken)
            .ConfigureAwait(false);

        var converted = await inventory
            .ConvertHoldAsync(
                holdId,
                tenantContext.OrganizationId,
                timeProvider.GetUtcNow(),
                cancellationToken)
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

    /// <summary>Reserves some of a slot's units for one channel.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="request">The channel, size, fallback rule and release time.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The allotment, or the reason it was refused.</returns>
    /// <remarks>
    /// <para>
    /// Units are carved out of the shared pool, so an allotment never changes the slot's total
    /// capacity. Both sides move in one transaction.
    /// </para>
    /// <para>
    /// <strong>The channel is not validated against a channel record, because there is no channel
    /// table until M6.</strong> An allotment can therefore name a channel that does not exist
    /// yet, which is a dangling reference that only matters once channels are real: until then
    /// nothing issues tokens carrying a <c>channel_id</c>, so no caller can reach the allotment.
    /// When <c>ChannelsController</c> lands, this gains a existence check and the column gains a
    /// foreign key. Recorded rather than worked around, because inventing a channels table two
    /// milestones early would be the larger mistake.
    /// </para>
    /// </remarks>
    public async Task<Result<AllotmentResponse>> SetAllotmentAsync(
        Guid slotId,
        SetAllotmentRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ChannelId == Guid.Empty)
        {
            return Result<AllotmentResponse>.Failure(InventoryErrors.AllotmentSettingsOnSharedPool);
        }

        var slot = await slots.GetAsync(slotId, cancellationToken).ConfigureAwait(false);
        if (slot is null)
        {
            return Result<AllotmentResponse>.Failure(SlotErrors.NotFound);
        }

        var shared = await inventory
            .FindPoolAsync(slotId, channelId: null, cancellationToken)
            .ConfigureAwait(false);

        if (shared is null)
        {
            return Result<AllotmentResponse>.Failure(InventoryErrors.PoolNotFound);
        }

        var change = await inventory
            .SetAllotmentAsync(
                RoutedId.CreateBeside(slotId),
                slotId,
                request.ChannelId,
                request.Units,
                request.AllowsSharedFallback,
                request.ReleaseAt,
                cancellationToken)
            .ConfigureAwait(false);

        if (!change.Applied)
        {
            // Which side refused is the difference between "that channel has already sold more
            // than that" and "the slot has not got that many units spare".
            return Result<AllotmentResponse>.Failure(change.AllotmentApplied
                ? InventoryErrors.AllotmentExceedsShared
                : InventoryErrors.AllotmentBelowCommitted);
        }

        await availability.EvictAsync(slotId, cancellationToken).ConfigureAwait(false);

        var allotment = await inventory
            .FindPoolAsync(slotId, request.ChannelId, cancellationToken)
            .ConfigureAwait(false);

        return allotment is null
            ? Result<AllotmentResponse>.Failure(InventoryErrors.PoolNotFound)
            : Result<AllotmentResponse>.Success(new AllotmentResponse(
                slotId,
                request.ChannelId,
                allotment.Capacity,
                allotment.Held,
                allotment.Sold,
                allotment.Available,
                allotment.AllowsSharedFallback,
                allotment.ReleaseAt));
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
