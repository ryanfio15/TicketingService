using System.Text.Json;
using Microsoft.Extensions.Logging;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Sharding;

namespace Ticketing.Application.Orders;

/// <summary>
/// Returns the money for tickets of a cancelled event, also to orders in another database
/// (docs/design/adr/0020).
/// </summary>
/// <param name="recorder">Records refunds.</param>
/// <param name="refunds">Refund persistence.</param>
/// <param name="cancellations">Counts what was refunded.</param>
/// <param name="settlement">Returns the money.</param>
/// <param name="sender">Asks the order's database.</param>
/// <param name="shards">Reaches it.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
public sealed partial class CancelledEventRefunds(
    RefundRecorder recorder,
    IRefundRepository refunds,
    ISlotCancellationRepository cancellations,
    RefundSettlement settlement,
    ShardTaskSender sender,
    IShardRunner shards,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    ILogger<CancelledEventRefunds> logger)
{
    private const string Actor = "slot-cancellation";

    /// <summary>Stages the refund of an order's voided tickets.</summary>
    /// <param name="order">The order, on the current shard.</param>
    /// <param name="tickets">The tickets that were voided.</param>
    /// <returns>
    /// The refund, or null when there is nothing to return: free tickets, or an order already refunded in
    /// full.
    /// </returns>
    /// <remarks>
    /// The frozen price on the order line, never a current one (invariant 4), and no fee: the venue called
    /// the event off, so keeping part of the buyer's money would be indefensible.
    /// </remarks>
    public Refund? Stage(Order order, IReadOnlyCollection<VoidedTicket> tickets)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(tickets);

        var amount = tickets.Sum(ticket =>
            order.Lines.FirstOrDefault(line => line.Id == ticket.LineId)?.UnitPrice ?? 0m);

        if (amount <= 0m)
        {
            return null;
        }

        var recorded = recorder.Record(
            order, amount, fee: 0m, $"{VoidReasonCode.SlotCancelled}", Actor, tickets.Select(t => t.Id));

        return recorded.IsSuccess ? recorded.Value : null;
    }

    /// <summary>Has an order in another database refunded, and counts it.</summary>
    /// <param name="task">The task, on the event's shard. Nothing may be staged.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How the refund ended, or null when there was none or it is not finished yet.</returns>
    public async Task<RefundStatus?> ContinueAsync(ShardTask task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);

        if (!await sender.AskAsync([task], cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var asked = JsonSerializer.Deserialize<VoidedTickets>(task.Payload)!;
        RefundStatus? status = null;

        if (task.Outcome == ShardTaskOutcome.Done)
        {
            try
            {
                status = await shards
                    .RunNearAsync<CancelledEventRefunds, RefundStatus>(
                        task.OrderId,
                        (there, token) => there.SettleAsync(task.OrderId, asked.Tickets[0].Id, token),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The refund is saved. Whatever stopped it must not stop the clean-up.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                NotSettled(logger, task.OrderId, ex);
                task.Retry(ex.Message, timeProvider.GetUtcNow());
                await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                return null;
            }

            var cancellation = await cancellations
                .FindBySlotCrossTenantAsync(asked.SlotId, cancellationToken)
                .ConfigureAwait(false);

            cancellation?.RecordRefund(succeeded: status == RefundStatus.Succeeded);
        }

        task.Complete(timeProvider.GetUtcNow());

        // Losing a race leaves the task open, and the worker repeats this without paying again.
        return await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false)
            ? status
            : null;
    }

    /// <summary>Settles the refund a ticket is part of, unless that was done before.</summary>
    /// <param name="orderId">The order, on the current shard.</param>
    /// <param name="ticketId">One of the voided tickets.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Whether the money went back.</returns>
    public async Task<RefundStatus> SettleAsync(
        Guid orderId,
        Guid ticketId,
        CancellationToken cancellationToken)
    {
        var refund = (await refunds
                .ListByOrderCrossTenantAsync(orderId, cancellationToken)
                .ConfigureAwait(false))
            .Single(r => r.Tickets.Any(ticket => ticket.TicketId == ticketId));

        if (refund.Status == RefundStatus.Pending)
        {
            await settlement.SettleAsync(refund, cancellationToken).ConfigureAwait(false);
        }

        return refund.Status;
    }

    [LoggerMessage(
        EventId = 1512,
        Level = LogLevel.Warning,
        Message = "The refund of order {OrderId} for a cancelled event is saved but not settled. Trying again.")]
    private static partial void NotSettled(ILogger logger, Guid orderId, Exception exception);
}
