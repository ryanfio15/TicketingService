using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>Units held for an exchange.</summary>
/// <param name="HoldId">The hold.</param>
/// <param name="Fee">What the product charges for an exchange.</param>
public sealed record HeldForExchange(Guid HoldId, decimal Fee);

/// <summary>
/// The first step of an exchange (docs/design/phase1.md section 11), on the database of the slot being
/// moved to.
/// </summary>
/// <param name="slots">Slot lookup.</param>
/// <param name="products">Product lookup, for the exchange fee.</param>
/// <param name="inventory">Places the hold.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class ExchangeTarget(
    ISlotRepository slots,
    IProductRepository products,
    IInventoryRepository inventory,
    TimeProvider timeProvider)
{
    /// <summary>Holds units of a slot on the current shard.</summary>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="slotId">The slot being moved to.</param>
    /// <param name="ticketTypeId">The ticket type being moved to.</param>
    /// <param name="quantity">How many.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The hold, or why there is none. Nothing about the original tickets changes.</returns>
    public async Task<Result<HeldForExchange>> HoldAsync(
        Guid organizationId,
        Guid slotId,
        Guid ticketTypeId,
        int quantity,
        CancellationToken cancellationToken)
    {
        var target = await slots.GetAsync(slotId, cancellationToken).ConfigureAwait(false);

        if (target is null)
        {
            return Result<HeldForExchange>.Failure(OrderErrors.NotFound);
        }

        var product = await products
            .GetAsync(target.ProductId, cancellationToken)
            .ConfigureAwait(false);

        if (product is null)
        {
            return Result<HeldForExchange>.Failure(OrderErrors.NotFound);
        }

        var pool = await inventory
            .FindPoolAsync(slotId, null, cancellationToken)
            .ConfigureAwait(false);

        if (pool is null)
        {
            return Result<HeldForExchange>.Failure(ExchangeErrors.TargetUnavailable);
        }

        var now = timeProvider.GetUtcNow();

        var hold = Hold.Place(
            organizationId,
            pool.PoolId,
            slotId,
            ticketTypeId,
            quantity,
            now,
            now.AddMinutes(Hold.CheckoutHoldMinutes));

        if (hold.IsFailure)
        {
            return Result<HeldForExchange>.Failure(hold.Error);
        }

        // The ordinary atomic statement.
        var placed = await inventory
            .PlaceHoldAsync(hold.Value, cancellationToken)
            .ConfigureAwait(false);

        return placed is null
            ? Result<HeldForExchange>.Failure(ExchangeErrors.TargetUnavailable)
            : Result<HeldForExchange>.Success(new HeldForExchange(placed.HoldId, product.ExchangeFee));
    }
}
