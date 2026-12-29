using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>What an event's product says about refunds, wherever the event is.</summary>
/// <param name="slots">Slot lookup, for the cutoff.</param>
/// <param name="products">Product lookup, for the policy.</param>
/// <param name="router">Says whether the event is on the current shard.</param>
/// <param name="shards">Reaches the others.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class RefundPolicy(
    ISlotRepository slots,
    IProductRepository products,
    IShardRouter router,
    IShardRunner shards,
    TimeProvider timeProvider)
{
    /// <summary>Finds what is kept of each ticket's price.</summary>
    /// <param name="slotId">The slot the ticket is for.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The fee per ticket, or why it cannot be refunded any more.</returns>
    public async Task<Result<decimal>> FindFeeAsync(Guid slotId, CancellationToken cancellationToken)
    {
        if (!await router.IsHereAsync(slotId, cancellationToken).ConfigureAwait(false))
        {
            return await shards
                .RunNearAsync<RefundPolicy, Result<decimal>>(
                    slotId,
                    (there, token) => there.FindFeeHereAsync(slotId, token),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return await FindFeeHereAsync(slotId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<decimal>> FindFeeHereAsync(
        Guid slotId,
        CancellationToken cancellationToken)
    {
        var slot = await slots.GetAsync(slotId, cancellationToken).ConfigureAwait(false);

        var product = slot is null
            ? null
            : await products.GetAsync(slot.ProductId, cancellationToken).ConfigureAwait(false);

        if (slot is null || product is null)
        {
            return Result<decimal>.Failure(OrderErrors.NotFound);
        }

        return product.IsRefundableAt(slot.StartsAt, timeProvider.GetUtcNow())
            ? Result<decimal>.Success(product.RefundFee)
            : Result<decimal>.Failure(RefundErrors.CutoffPassed);
    }
}
