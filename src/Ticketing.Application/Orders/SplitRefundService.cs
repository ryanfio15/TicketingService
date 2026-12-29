using System.Text.Json;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Sharding;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Orders;

/// <summary>
/// Refunds tickets of an order whose events are on more than one database (docs/design/adr/0020).
/// </summary>
/// <param name="orders">Order persistence.</param>
/// <param name="tasks">What each event's database still has to do.</param>
/// <param name="sender">Asks them.</param>
/// <param name="recorder">Records the refund.</param>
/// <param name="settlement">Returns the money.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// The tickets are taken back first, one task per event, and the refund is recorded with the last answer,
/// for the tickets that really came back. In the other order, somebody who is being scanned at the gate at
/// that moment would get in and get the money.
/// </remarks>
public sealed class SplitRefundService(
    IOrderRepository orders,
    IShardTaskRepository tasks,
    ShardTaskSender sender,
    RefundRecorder recorder,
    RefundSettlement settlement,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Takes tickets back and returns their money.</summary>
    /// <param name="order">The order, on the current shard. Nothing may be staged.</param>
    /// <param name="request">Which tickets, and what they are worth. Already checked.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The refund; <see cref="TicketErrors.NotRefundable"/> when no ticket could be taken back; or
    /// <see cref="RefundErrors.InProgress"/> when the worker has to finish it.
    /// </returns>
    public async Task<Result<Refund>> RefundAsync(
        Order order,
        TakeBack request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(request);

        // One at a time, so that every open task belongs to the same refund.
        if ((await ListOpenAsync(order, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            await ContinueAsync(order, cancellationToken).ConfigureAwait(false);

            return Result<Refund>.Failure(RefundErrors.InProgress);
        }

        orders.MarkChanged(order);

        foreach (var tickets in request.Tickets.GroupBy(ticket => RoutedId.SliceOf(ticket.SlotId)))
        {
            tasks.Add(ShardTask.Create(
                order.OrganizationId,
                order.Id,
                tickets.First().SlotId,
                ShardTaskKind.TakeBack,
                JsonSerializer.Serialize(request with { Tickets = [.. tickets] }),
                timeProvider.GetUtcNow(),
                ShardTaskSender.FirstRetryAfter).Value);
        }

        return await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false)
            ? await ContinueAsync(order, cancellationToken).ConfigureAwait(false)
            : Result<Refund>.Failure(RefundErrors.InProgress);
    }

    /// <summary>Asks each event's database that has not answered, then pays if all have.</summary>
    /// <param name="order">The order. Nothing may be staged.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>As for <see cref="RefundAsync"/>.</returns>
    public async Task<Result<Refund>> ContinueAsync(Order order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        var open = await ListOpenAsync(order, cancellationToken).ConfigureAwait(false);

        if (open.Count == 0 || !await sender.AskAsync(open, cancellationToken).ConfigureAwait(false))
        {
            return Result<Refund>.Failure(RefundErrors.InProgress);
        }

        var returned = open
            .Where(task => task.Outcome == ShardTaskOutcome.Done)
            .Select(task => JsonSerializer.Deserialize<TakeBack>(task.Payload)!)
            .ToList();
        var tickets = returned.SelectMany(part => part.Tickets).ToList();
        var fee = tickets.Sum(ticket => ticket.Fee);
        var amount = tickets.Sum(ticket => ticket.Price) - fee;

        Refund? refund = null;

        // Zero when nothing came back, or when what did come back was free.
        if (amount > 0m)
        {
            var recorded = recorder.Record(
                order, amount, fee, returned[0].Reason, returned[0].Actor, tickets.Select(t => t.Id));

            // Checked before the tickets were taken, so this is a bug. The tasks stay open and visible.
            refund = recorded.IsSuccess
                ? recorded.Value
                : throw new InvalidOperationException(
                    $"Tickets of order {order.Id} were taken back but cannot be refunded: {recorded.Error.Code}.");
        }

        var now = timeProvider.GetUtcNow();
        open.ForEach(task => task.Complete(now));

        if (!await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false))
        {
            // Somebody else changed the order just now. If that did not finish this, the worker will.
            return Result<Refund>.Failure(RefundErrors.InProgress);
        }

        if (refund is null)
        {
            return Result<Refund>.Failure(TicketErrors.NotRefundable);
        }

        // After the commit, like every refund: one the provider never heard of is found and sent again.
        await settlement.SettleAsync(refund, cancellationToken).ConfigureAwait(false);

        return Result<Refund>.Success(refund);
    }

    private async Task<List<ShardTask>> ListOpenAsync(Order order, CancellationToken cancellationToken) =>
        [.. (await tasks.ListByOrderAsync(order.Id, cancellationToken).ConfigureAwait(false))
            .Where(task => task.Kind == ShardTaskKind.TakeBack && task.CompletedAt is null)];
}
