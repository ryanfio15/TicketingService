using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;

namespace Ticketing.Application.Inventory;

/// <summary>Placing and reading holds on a slot's inventory (spec section 6).</summary>
/// <param name="inventory">The conditional-SQL inventory repository.</param>
/// <param name="slots">Slot persistence, to confirm the slot exists before holding against it.</param>
/// <param name="products">Product persistence, for the product's configured hold duration.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">The clock, for the hold's expiry.</param>
public sealed class InventoryService(
    IInventoryRepository inventory,
    ISlotRepository slots,
    IProductRepository products,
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

        if (slot.Status == SlotStatus.Cancelled)
        {
            return Result<HoldResponse>.Failure(SlotErrors.CancelledIsReadOnly);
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

        var now = timeProvider.GetUtcNow();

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

        // Null is the expected answer when someone else got there first, not an exception.
        return placement is null
            ? Result<HoldResponse>.Failure(InventoryErrors.Insufficient)
            : Result<HoldResponse>.Success(new HoldResponse(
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
        await inventory.ReleaseHoldAsync(holdId, cancellationToken).ConfigureAwait(false);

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
        var converted = await inventory
            .ConvertHoldAsync(holdId, timeProvider.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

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
        var pool = await inventory
            .FindPoolAsync(slotId, channelId: null, cancellationToken)
            .ConfigureAwait(false);

        return pool is null
            ? Result<AvailabilityResponse>.Failure(InventoryErrors.PoolNotFound)
            : Result<AvailabilityResponse>.Success(new AvailabilityResponse(
                slotId,
                pool.Capacity,
                pool.Held,
                pool.Sold,
                pool.Available));
    }
}
