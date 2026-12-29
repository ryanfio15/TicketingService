using Ticketing.Application.Orders;
using Ticketing.Domain.Sharding;

namespace Ticketing.Application.Sharding;

/// <summary>Continues whatever the worker finds unfinished between databases.</summary>
/// <param name="orders">Order persistence.</param>
/// <param name="tasks">What is left to do.</param>
/// <param name="sales">Finishes sales.</param>
/// <param name="refunds">Finishes refunds somebody asked for.</param>
/// <param name="exchanges">Finishes exchanges.</param>
/// <param name="cancelledEvents">Finishes refunds for cancelled events.</param>
public sealed class ShardTaskContinuation(
    IOrderRepository orders,
    IShardTaskRepository tasks,
    SplitOrderService sales,
    SplitRefundService refunds,
    SplitExchangeService exchanges,
    CancelledEventRefunds cancelledEvents)
{
    /// <summary>Continues an order's unfinished tasks on the current shard.</summary>
    /// <param name="orderId">The order, which is elsewhere when an event here was cancelled.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    public async Task ContinueAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var open = (await tasks.ListByOrderAsync(orderId, cancellationToken).ConfigureAwait(false))
            .Where(task => task.CompletedAt is null)
            .ToList();

        var order = await orders.GetCrossTenantAsync(orderId, cancellationToken).ConfigureAwait(false);

        if (order is not null && open.Exists(task => task.Kind == ShardTaskKind.Sell))
        {
            await sales.ContinueAsync(order, cancellationToken).ConfigureAwait(false);
        }

        if (order is not null && open.Exists(task => task.Kind == ShardTaskKind.TakeBack))
        {
            await refunds.ContinueAsync(order, cancellationToken).ConfigureAwait(false);
        }

        if (order is not null && open.Exists(SplitExchangeService.IsOpenStep))
        {
            await exchanges.ContinueAllAsync(order, cancellationToken).ConfigureAwait(false);
        }

        // After the sale, because an order can only be refunded once it is confirmed, and after the
        // exchanges, because they put a price on their tickets.
        foreach (var task in open.Where(task => task.Kind == ShardTaskKind.RefundCancelled))
        {
            await cancelledEvents.ContinueAsync(task, cancellationToken).ConfigureAwait(false);
        }
    }
}
