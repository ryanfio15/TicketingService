using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Orders;
using Ticketing.Application.Payments;
using Ticketing.Application.Pricing;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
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
/// <param name="refunds">Refund persistence.</param>
/// <param name="payments">Payment lookup, for the provider reference.</param>
/// <param name="inventory">Returns units to the pool.</param>
/// <param name="promoCodes">Promo-code use accounting.</param>
/// <param name="gateway">The payment provider.</param>
/// <param name="outbox">Events, written in the same transaction (invariant 5).</param>
/// <param name="auditLog">Sensitive actions are audited (invariant 9).</param>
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
    IRefundRepository refunds,
    IPaymentRepository payments,
    IInventoryRepository inventory,
    IPromoCodeStore promoCodes,
    IPaymentGateway gateway,
    IOutbox outbox,
    IAuditLog auditLog,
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
        var ordersById = await LoadOrdersAsync(batch, cancellationToken).ConfigureAwait(false);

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

        await ReturnUnitsAsync(cancellation, voided, ordersById, cancellationToken).ConfigureAwait(false);

        var prepared = await PrepareRefundsAsync(voided, ordersById, cancellationToken)
            .ConfigureAwait(false);

        // One commit: tickets void, units back, refunds Pending, events queued. The voided count
        // goes in now, because that part is done whatever the provider says next; the refund
        // counts wait until the calls have actually been made.
        cancellation.RecordBatch(voided.Count, refundedOrders: 0, failedRefunds: 0);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var failed = await SettleAsync(prepared, cancellationToken).ConfigureAwait(false);

        cancellation.RecordBatch(0, prepared.Count - failed, failed);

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
            prepared.Count - failed,
            failed,
            finished);
    }

    private async Task<Dictionary<Guid, Order>> LoadOrdersAsync(
        IReadOnlyList<Ticket> batch,
        CancellationToken cancellationToken)
    {
        var found = new Dictionary<Guid, Order>();

        foreach (var orderId in batch.Select(t => t.OrderId).Distinct())
        {
            var order = await orders
                .GetCrossTenantAsync(orderId, cancellationToken)
                .ConfigureAwait(false);

            if (order is not null)
            {
                found[orderId] = order;
            }
        }

        return found;
    }

    /// <summary>Records a <c>Pending</c> refund per affected order, against the frozen prices.</summary>
    private async Task<List<PendingRefund>> PrepareRefundsAsync(
        List<Ticket> voided,
        Dictionary<Guid, Order> ordersById,
        CancellationToken cancellationToken)
    {
        var prepared = new List<PendingRefund>();

        foreach (var group in voided.GroupBy(t => t.OrderId))
        {
            if (!ordersById.TryGetValue(group.Key, out var order))
            {
                continue;
            }

            // Invariant 4: the frozen unit price from the order line, never a current one. A venue
            // that has since raised its prices refunds what the buyer actually paid.
            var amount = 0m;

            foreach (var ticket in group)
            {
                var line = order.Lines.FirstOrDefault(l => l.Id == ticket.OrderLineId);
                if (line is not null)
                {
                    amount += line.UnitPrice;
                }
            }

            // Spec section 11 charges no fee here: the venue called the event off, so keeping part
            // of the buyer's money for the privilege would be indefensible.
            if (amount <= 0m || order.Refund(amount).IsFailure)
            {
                // Nothing to return: a zero-priced comp, or an order already refunded in full by a
                // support agent before the cancellation reached it. The void above still stands.
                continue;
            }

            var refund = Refund.Record(
                order.OrganizationId,
                order.Id,
                $"{VoidReasonCode.SlotCancelled}",
                amount,
                fee: 0m,
                order.Currency,
                "slot-cancellation",
                timeProvider.GetUtcNow());

            if (refund.IsFailure)
            {
                continue;
            }

            foreach (var ticket in group)
            {
                refund.Value.Include(ticket.Id);
            }

            refunds.Add(refund.Value);

            // Same rule as a plain void: the sale never really happened, so the campaign is not
            // charged for it. The statement is guarded by ReturnedAt IS NULL, so it returns once.
            await promoCodes
                .ReturnForOrderAsync(
                    order.Id,
                    order.OrganizationId,
                    timeProvider.GetUtcNow(),
                    cancellationToken)
                .ConfigureAwait(false);

            outbox.Queue(
                order.OrganizationId,
                "order.refunded",
                RefundEvent(refund.Value, order),
                EventAudience.Sale(order.ChannelId));

            auditLog.RecordFor(
                order.OrganizationId,
                "slot-cancellation",
                nameof(Refund),
                refund.Value.Id.ToString(),
                "Refunded",
                after: RefundEvent(refund.Value, order));

            prepared.Add(new PendingRefund(refund.Value, order));
        }

        return prepared;
    }

    /// <summary>Calls the provider for each recorded refund, after the commit.</summary>
    /// <returns>How many the provider refused.</returns>
    private async Task<int> SettleAsync(
        List<PendingRefund> prepared,
        CancellationToken cancellationToken)
    {
        var failed = 0;

        foreach (var (refund, order) in prepared)
        {
            var payment = await payments
                .GetByOrderAsync(order.Id, cancellationToken)
                .ConfigureAwait(false);

            if (payment is null)
            {
                // A zero-total or OnAccount order never had a provider payment, so there is
                // nothing to call: the credit shows up in reconciliation instead.
                refund.Succeed(timeProvider.GetUtcNow());

                continue;
            }

            var currency = Currency.FromCode(refund.Currency);
            var money = Money.Of(refund.Amount, currency.Value);

            var result = await gateway
                // The refund's own id as the idempotency key, so a retried pass refunds once.
                .RefundAsync(payment.ProviderRef, money, refund.Id.ToString(), cancellationToken)
                .ConfigureAwait(false);

            if (result.IsFailure)
            {
                // Spec section 11: "A failed refund goes to a finance queue; the tickets stay
                // invalid because money is owed, not tickets."
                refund.Fail(result.Error.Message);
                failed++;
            }
            else
            {
                refund.Succeed(timeProvider.GetUtcNow());
                payment.Refund(refund.Amount);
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
                .ReturnSoldUnitsAsync(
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

    private static string RefundEvent(Refund refund, Order order) =>
        $$"""
        {"refundId":"{{refund.Id}}","orderId":"{{order.Id}}","organizationId":"{{order.OrganizationId}}","amount":{{refund.Amount.ToString(CultureInfo.InvariantCulture)}},"fee":0,"currency":"{{refund.Currency}}","status":"{{refund.Status}}"}
        """;

    private sealed record PendingRefund(Refund Refund, Order Order);
}
