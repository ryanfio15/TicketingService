using System.Globalization;
using System.Text.Json;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Orders;
using Ticketing.Application.Pricing;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Sharding;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Catalog.Slots;

/// <summary>What one pass of a slot cancellation achieved.</summary>
/// <param name="SlotId">The slot worked on, or <see cref="Guid.Empty"/> when there was none.</param>
/// <param name="Voided">Admissions voided in this batch.</param>
/// <param name="RefundedOrders">Orders refunded in this batch.</param>
/// <param name="FailedRefunds">Refunds the provider refused in this batch.</param>
/// <param name="Finished">Whether the clean-up is now complete.</param>
public readonly record struct SlotCancellationBatch(
    Guid SlotId,
    int Voided,
    int RefundedOrders,
    int FailedRefunds,
    bool Finished)
{
    /// <summary>Whether this pass found anything to do.</summary>
    public bool DidWork => SlotId != Guid.Empty;
}

/// <summary>
/// Voids and refunds a cancelled slot's admissions in batches (docs/design/phase1.md section 11).
/// </summary>
/// <param name="cancellations">Unfinished cancellations.</param>
/// <param name="tickets">The slot's still-live admissions.</param>
/// <param name="slots">Slot lookup, for whether units come back.</param>
/// <param name="orders">Order lookup, for the frozen prices.</param>
/// <param name="tasks">Refunds to ask of other databases.</param>
/// <param name="router">Says whether an order is on the slot's shard.</param>
/// <param name="shards">Reaches those that are not.</param>
/// <param name="cancelledRefunds">Records each refund.</param>
/// <param name="inventory">Returns units to the pool.</param>
/// <param name="promoCodes">Promo-code use accounting.</param>
/// <param name="settlement">Sends each recorded refund to the provider.</param>
/// <param name="outbox">Events, written in the same transaction (invariant 5).</param>
/// <param name="unitOfWork">Commits each batch.</param>
/// <param name="timeProvider">Clock.</param>
/// <remarks>
/// <para>
/// Spec section 11 makes the batch size part of the design: "The worker voids every ticket and
/// refunds every order for the slot in batches of 100." One batch is one transaction followed by
/// its provider calls, so a cancelled slot with four thousand admissions is forty recoverable
/// steps rather than one four-thousand-call transaction that fails at the first refusal.
/// </para>
/// <para>
/// Every read here is cross-tenant and every write names its organization explicitly. The worker
/// has no tenant and never will; nothing in this type takes an id from a client, only from a
/// cancellation row the admin API wrote (ADR 0007).
/// </para>
/// <para>
/// Order of operations within a batch mirrors <see cref="Orders.RefundService"/> and for the same
/// reason: the admissions are void and the refunds recorded <em>before</em> the provider is
/// called, so a crash in between leaves <c>Pending</c> refunds that a later pass retries under
/// the same idempotency key, never a valid ticket for money already returned.
/// </para>
/// </remarks>
public sealed class SlotCancellationProcessor(
    ISlotCancellationRepository cancellations,
    ITicketRepository tickets,
    ISlotRepository slots,
    IOrderRepository orders,
    IShardTaskRepository tasks,
    IShardRouter router,
    IShardRunner shards,
    CancelledEventRefunds cancelledRefunds,
    IInventoryRepository inventory,
    IPromoCodeStore promoCodes,
    RefundSettlement settlement,
    IOutbox outbox,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Works one batch of the oldest unfinished cancellation.</summary>
    /// <param name="batchSize">How many admissions to handle. Spec section 11 uses 100.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the pass achieved, or an empty batch when there was nothing to do.</returns>
    /// <remarks>
    /// Oldest first, so a slot cancelled an hour ago is not held up behind one cancelled a minute
    /// ago. This is the worker's entry point.
    /// </remarks>
    public async Task<SlotCancellationBatch> ProcessOneAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        var pending = await cancellations
            .ListUnfinishedAsync(1, cancellationToken)
            .ConfigureAwait(false);

        return pending.Count == 0
            ? default
            : await ProcessAsync(pending[0], batchSize, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Works one batch of a named slot's cancellation.</summary>
    /// <param name="slotId">The cancelled slot.</param>
    /// <param name="batchSize">How many admissions to handle.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the pass achieved, or an empty batch when there is nothing left to do.</returns>
    /// <remarks>
    /// Same work as <see cref="ProcessOneAsync"/> against one slot instead of whichever is oldest.
    /// It exists so a particular cancellation can be driven to completion deliberately — which is
    /// what the tests do, and what an operator pushing a stalled clean-up would need.
    /// </remarks>
    public async Task<SlotCancellationBatch> ProcessSlotAsync(
        Guid slotId,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var cancellation = await cancellations
            .FindBySlotCrossTenantAsync(slotId, cancellationToken)
            .ConfigureAwait(false);

        return cancellation is null || cancellation.Status == SlotCancellationStatus.Completed
            ? default
            : await ProcessAsync(cancellation, batchSize, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SlotCancellationBatch> ProcessAsync(
        SlotCancellation cancellation,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var batch = await tickets
            .ListLiveForSlotCrossTenantAsync(cancellation.SlotId, batchSize, cancellationToken)
            .ConfigureAwait(false);

        if (batch.Count == 0)
        {
            cancellation.Complete(timeProvider.GetUtcNow());
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return new SlotCancellationBatch(cancellation.SlotId, 0, 0, 0, Finished: true);
        }

        var voidedAt = timeProvider.GetUtcNow();
        var reason = $"{VoidReasonCode.SlotCancelled}: {cancellation.Reason}";
        var voided = new List<Ticket>(batch.Count);
        var (ordersById, remote) = await LoadOrdersAsync(batch, cancellationToken).ConfigureAwait(false);

        foreach (var ticket in batch)
        {
            // A ticket already through the gate keeps its redemption; the slot was cancelled after
            // somebody was admitted, which is a mess for a human, not something to overwrite here.
            if (ticket.Void(reason, voidedAt).IsFailure)
            {
                continue;
            }

            voided.Add(ticket);

            outbox.Queue(
                ticket.OrganizationId,
                "ticket.voided",
                TicketEvent(ticket, voidedAt),
                EventAudience.Sale(ordersById.GetValueOrDefault(ticket.OrderId)?.ChannelId));
        }

        var (prepared, elsewhere) = await PrepareRefundsAsync(
                cancellation, voided, ordersById, remote, cancellationToken)
            .ConfigureAwait(false);

        // One commit: tickets void, units back, refunds Pending, events queued. The voided count
        // goes in now, because that part is done whatever the provider says next; the refund
        // counts wait until the calls have actually been made.
        cancellation.RecordBatch(voided.Count, refundedOrders: 0, failedRefunds: 0);
        await unitOfWork
            .SaveChangesAsync(
                token => ReturnUnitsAsync(cancellation, voided, ordersById, token),
                cancellationToken)
            .ConfigureAwait(false);

        var failed = await SettleAsync(prepared, cancellationToken).ConfigureAwait(false);

        var refunded = prepared.Count - failed;

        cancellation.RecordBatch(0, refunded, failed);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // These count themselves. The worker finishes any that cannot be finished now, even after the
        // clean-up is complete, so that one database being down does not hold up the rest.
        foreach (var task in elsewhere)
        {
            var status = await cancelledRefunds
                .ContinueAsync(task, cancellationToken)
                .ConfigureAwait(false);

            refunded += status == RefundStatus.Succeeded ? 1 : 0;
            failed += status == RefundStatus.Failed ? 1 : 0;
        }

        // A short batch means there was nothing more to take, so this was the last one.
        var finished = false;

        if (batch.Count < batchSize)
        {
            cancellation.Complete(timeProvider.GetUtcNow());
            finished = true;
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return new SlotCancellationBatch(
            cancellation.SlotId,
            voided.Count,
            refunded,
            failed,
            finished);
    }

    /// <returns>The orders, and the ids of those that are in another database.</returns>
    private async Task<(Dictionary<Guid, Order> Found, HashSet<Guid> Remote)> LoadOrdersAsync(
        IReadOnlyList<Ticket> batch,
        CancellationToken cancellationToken)
    {
        var found = new Dictionary<Guid, Order>();
        var remote = new HashSet<Guid>();

        foreach (var orderId in batch.Select(t => t.OrderId).Distinct())
        {
            // An order with events in several databases may be in another one than this slot.
            var isHere = await router.IsHereAsync(orderId, cancellationToken).ConfigureAwait(false);
            var order = isHere
                ? await orders.GetCrossTenantAsync(orderId, cancellationToken).ConfigureAwait(false)
                : await shards
                    .RunNearAsync<IOrderRepository, Order?>(
                        orderId,
                        (there, token) => there.GetCrossTenantAsync(orderId, token),
                        cancellationToken)
                    .ConfigureAwait(false);

            if (order is not null)
            {
                found[orderId] = order;
            }

            if (!isHere)
            {
                remote.Add(orderId);
            }
        }

        return (found, remote);
    }

    /// <summary>
    /// Records a <c>Pending</c> refund per affected order. An order that cannot be refunded in this
    /// transaction gets a task instead.
    /// </summary>
    private async Task<(List<Refund> Refunds, List<ShardTask> Tasks)> PrepareRefundsAsync(
        SlotCancellation cancellation,
        List<Ticket> voided,
        Dictionary<Guid, Order> ordersById,
        HashSet<Guid> remote,
        CancellationToken cancellationToken)
    {
        var prepared = new List<Refund>();
        var elsewhere = new List<ShardTask>();
        var now = timeProvider.GetUtcNow();

        foreach (var group in voided.GroupBy(t => t.OrderId))
        {
            if (!ordersById.TryGetValue(group.Key, out var order))
            {
                continue;
            }

            var tickets = group.Select(t => new VoidedTicket(t.Id, t.OrderLineId)).ToList();

            // Waiting for payment with tickets already issued means another of its events, in another
            // database, has not answered yet. It cannot be refunded before it is confirmed. A ticket whose line
            // is missing comes from an exchange that has not reached the order yet.
            if (order.Status == OrderStatus.PendingPayment
                || !tickets.TrueForAll(t => order.Lines.Any(line => line.Id == t.LineId))
                || remote.Contains(order.Id))
            {
                var task = ShardTask.Create(
                    order.OrganizationId,
                    order.Id,
                    order.Id,
                    ShardTaskKind.RefundCancelled,
                    JsonSerializer.Serialize(new VoidedTickets(cancellation.SlotId, tickets)),
                    now,
                    ShardTaskSender.FirstRetryAfter,
                    cancellation.SlotId).Value;

                tasks.Add(task);
                elsewhere.Add(task);
            }
            else if (cancelledRefunds.Stage(order, tickets) is { } refund)
            {
                prepared.Add(refund);
            }
            else
            {
                // Nothing to return: a zero-priced comp, or an order already refunded in full by a
                // support agent before the cancellation reached it. The void above still stands.
                continue;
            }

            // Same rule as a plain void: the sale never really happened, so the campaign is not
            // charged for it. The statement is guarded by ReturnedAt IS NULL, so it returns once.
            await promoCodes
                .ReturnForOrderAsync(order.Id, order.OrganizationId, now, cancellationToken)
                .ConfigureAwait(false);
        }

        return (prepared, elsewhere);
    }

    /// <summary>Calls the provider for each recorded refund, after the commit.</summary>
    /// <returns>How many the provider refused.</returns>
    private async Task<int> SettleAsync(
        List<Refund> prepared,
        CancellationToken cancellationToken)
    {
        var failed = 0;

        foreach (var refund in prepared)
        {
            // Spec section 11: "A failed refund goes to a finance queue; the tickets stay
            // invalid because money is owed, not tickets."
            await settlement.SettleAsync(refund, cancellationToken).ConfigureAwait(false);

            if (refund.Status == RefundStatus.Failed)
            {
                failed++;
            }
        }

        return failed;
    }
    /// <summary>Returns the voided units to their pools, when the slot is still ahead.</summary>
    private async Task ReturnUnitsAsync(
        SlotCancellation cancellation,
        List<Ticket> voided,
        Dictionary<Guid, Order> ordersById,
        CancellationToken cancellationToken)
    {
        if (voided.Count == 0)
        {
            return;
        }

        var slot = await slots
            .GetCrossTenantAsync(cancellation.SlotId, cancellationToken)
            .ConfigureAwait(false);

        if (slot is null || slot.StartsAt <= timeProvider.GetUtcNow())
        {
            return;
        }

        foreach (var group in voided.GroupBy(t => t.OrderLineId))
        {
            var line = ordersById.GetValueOrDefault(group.First().OrderId)?.Lines
                .FirstOrDefault(l => l.Id == group.Key);

            if (line is null)
            {
                continue;
            }

            await inventory
                .ReturnSoldUnitsInTransactionAsync(
                    line.HoldId,
                    cancellation.OrganizationId,
                    group.Count(),
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static string TicketEvent(Ticket ticket, DateTimeOffset voidedAt) =>
        $$"""
        {"ticketId":"{{ticket.Id}}","orderId":"{{ticket.OrderId}}","organizationId":"{{ticket.OrganizationId}}","slotId":"{{ticket.SlotId}}","reasonCode":"{{VoidReasonCode.SlotCancelled}}","status":"{{ticket.Status}}","voidedAt":"{{voidedAt.ToString("O", CultureInfo.InvariantCulture)}}"}
        """;
}
