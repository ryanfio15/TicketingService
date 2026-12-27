using Ticketing.Application.Inventory;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>Questions about an order's holds that every confirmation path has to ask.</summary>
internal static class OrderHoldExtensions
{
    /// <summary>
    /// Tells "these units were already sold to this order" from "the units are gone".
    /// </summary>
    /// <param name="inventory">Hold lookup.</param>
    /// <param name="order">The order whose holds would not convert.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when every line's hold is already <c>Converted</c>.</returns>
    /// <remarks>
    /// <c>ConvertHoldAsync</c> answers false for both, and treating the first as the second
    /// refunds a perfectly good sale. A hold belongs to one order, so <c>Converted</c> can only
    /// mean the units went to this one. Anything else -- expired, released, missing -- means they
    /// really are unavailable and the buyer has to be refunded.
    /// </remarks>
    public static async Task<bool> AreHoldsConvertedAsync(
        this IInventoryRepository inventory,
        Order order,
        CancellationToken cancellationToken)
    {
        foreach (var line in order.Lines)
        {
            var hold = await inventory
                .FindHoldAsync(line.HoldId, order.OrganizationId, cancellationToken)
                .ConfigureAwait(false);

            if (hold is null || hold.Status != HoldStatus.Converted)
            {
                return false;
            }
        }

        // An order with no lines has no converted holds; "all of none" must not read as sold.
        return order.Lines.Count > 0;
    }

    /// <summary>Whether none of an order's holds protect or sold any units any more.</summary>
    /// <param name="inventory">The inventory port.</param>
    /// <param name="order">The order whose holds to look at.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when every hold has expired or been released.</returns>
    /// <remarks>
    /// Reads the status rather than the expiry time. The sweep runs every few seconds, and until
    /// it has run the units are still counted as held.
    /// </remarks>
    public static async Task<bool> HaveHoldsLapsedAsync(
        this IInventoryRepository inventory,
        Order order,
        CancellationToken cancellationToken)
    {
        foreach (var line in order.Lines)
        {
            var hold = await inventory
                .FindHoldAsync(line.HoldId, order.OrganizationId, cancellationToken)
                .ConfigureAwait(false);

            if (hold?.Status is HoldStatus.Active or HoldStatus.Converted)
            {
                return false;
            }
        }

        return true;
    }
}
