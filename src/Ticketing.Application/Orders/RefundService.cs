using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Inventory;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Orders;

/// <summary>Refunding named tickets (docs/design/phase1.md section 11).</summary>
/// <param name="orders">Order lookup.</param>
/// <param name="tickets">Finds the order's tickets.</param>
/// <param name="policy">The products' refund policies.</param>
/// <param name="splitOrders">Says whether the order's events are on several databases.</param>
/// <param name="splitRefunds">Refunds those.</param>
/// <param name="slots">Slot lookup, for whether units come back.</param>
/// <param name="inventory">Returns units to the pool.</param>
/// <param name="recorder">Records the refund.</param>
/// <param name="settlement">Sends the recorded refund to the provider.</param>
/// <param name="authority">What the caller's role may approve.</param>
/// <param name="currentActor">Who is asking.</param>
/// <param name="unitOfWork">Commits step one.</param>
/// <param name="timeProvider">Clock.</param>
public sealed class RefundService(
    IOrderRepository orders,
    OrderTickets tickets,
    RefundPolicy policy,
    SplitOrderService splitOrders,
    SplitRefundService splitRefunds,
    ISlotRepository slots,
    IInventoryRepository inventory,
    RefundRecorder recorder,
    RefundSettlement settlement,
    IRefundAuthority authority,
    ICurrentActor currentActor,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Refunds the named tickets on an order.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="request">Which tickets, and why.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The refund, or why it was refused.</returns>
    /// <remarks>
    /// Three steps, as spec section 11 requires, and in this order for a reason: the tickets are
    /// invalidated and the refund recorded in one transaction *before* the provider is called, so
    /// a crash between the two leaves a <c>Pending</c> refund that can be retried with the same
    /// idempotency key rather than an admission that is still valid for money already returned.
    /// </remarks>
    public async Task<Result<RefundResponse>> RefundAsync(
        Guid orderId,
        RefundRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TicketIds is not { Count: > 0 })
        {
            return Result<RefundResponse>.Failure(RefundErrors.NoTickets);
        }

        var order = await orders.GetAsync(orderId, cancellationToken).ConfigureAwait(false);
        if (order is null)
        {
            return Result<RefundResponse>.Failure(OrderErrors.NotFound);
        }

        var issued = await tickets.ListAsync(order, cancellationToken).ConfigureAwait(false);
        var requested = request.TicketIds.Distinct().ToList();

        var selected = issued.Where(t => requested.Contains(t.Id)).ToList();
        if (selected.Count != requested.Count)
        {
            // Naming a ticket from another order is a mistake worth reporting rather than
            // quietly refunding whatever happened to match.
            return Result<RefundResponse>.Failure(RefundErrors.TicketsNotOnOrder);
        }

        var redeemed = selected.Any(t => t.RedemptionCount > 0);
        if (redeemed)
        {
            // Spec section 11: after-sale actions do not apply to a ticket already used. Somebody
            // who has been through the gate has had what they paid for.
            return Result<RefundResponse>.Failure(TicketErrors.AlreadyRedeemed);
        }

        if (selected.Exists(t => t.Status != TicketStatus.Issued))
        {
            // Marking a refunded ticket again changes nothing, so without this its money would be
            // returned a second time out of what was paid for the order's other tickets.
            return Result<RefundResponse>.Failure(TicketErrors.NotRefundable);
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return Result<RefundResponse>.Failure(RefundErrors.ReasonRequired);
        }

        var priced = await PriceAsync(order, selected, cancellationToken).ConfigureAwait(false);
        if (priced.IsFailure)
        {
            return Result<RefundResponse>.Failure(priced.Error);
        }

        var fee = priced.Value.Sum(ticket => ticket.Fee);
        var amount = priced.Value.Sum(ticket => ticket.Price) - fee;

        if (amount <= 0m)
        {
            return Result<RefundResponse>.Failure(RefundErrors.AmountInvalid);
        }

        if (!authority.MayApprove(amount))
        {
            return Result<RefundResponse>.Failure(RefundErrors.ExceedsAuthority);
        }

        if (await splitOrders.IsSplitAsync(order, cancellationToken).ConfigureAwait(false))
        {
            // Checked now, because tickets taken back in another database cannot be un-taken.
            var refundable = order.CheckRefundable(amount);
            if (refundable.IsFailure)
            {
                return Result<RefundResponse>.Failure(refundable.Error);
            }

            var split = await splitRefunds
                .RefundAsync(
                    order,
                    new TakeBack(request.Reason, currentActor.ActorId, priced.Value),
                    cancellationToken)
                .ConfigureAwait(false);

            return split.IsFailure
                ? Result<RefundResponse>.Failure(split.Error)
                : Result<RefundResponse>.Success(RefundMapping.ToResponse(split.Value, order.Currency));
        }

        var recordedAt = timeProvider.GetUtcNow();

        foreach (var ticket in selected)
        {
            var marked = ticket.MarkRefunded(recordedAt);
            if (marked.IsFailure)
            {
                return Result<RefundResponse>.Failure(marked.Error);
            }
        }

        var refund = recorder.Record(
            order, amount, fee, request.Reason, currentActor.ActorId, selected.Select(t => t.Id));

        if (refund.IsFailure)
        {
            return Result<RefundResponse>.Failure(refund.Error);
        }

        // Step one commits: tickets invalid, inventory returned, refund Pending, event queued.
        await unitOfWork
            .SaveChangesAsync(
                token => ReturnInventoryAsync(order, selected, token),
                cancellationToken)
            .ConfigureAwait(false);

        // Steps two and three. Deliberately after the commit, for the same reason checkout asks
        // for its payment intent after committing the order: a provider call inside the
        // transaction holds locks across a network round trip, and an unrecorded refund that the
        // provider has already paid is unrecoverable, whereas a Pending one is just unfinished.
        await settlement.SettleAsync(refund.Value, cancellationToken).ConfigureAwait(false);

        return Result<RefundResponse>.Success(RefundMapping.ToResponse(refund.Value, order.Currency));
    }

    /// <summary>Works out what was paid for each ticket, and what the policy keeps.</summary>
    private async Task<Result<IReadOnlyList<ReturnedTicket>>> PriceAsync(
        Order order,
        List<Ticket> selected,
        CancellationToken cancellationToken)
    {
        var priced = new List<ReturnedTicket>();

        foreach (var forSlot in selected.GroupBy(ticket => ticket.SlotId))
        {
            var fee = await policy.FindFeeAsync(forSlot.Key, cancellationToken).ConfigureAwait(false);
            if (fee.IsFailure)
            {
                return Result<IReadOnlyList<ReturnedTicket>>.Failure(fee.Error);
            }

            foreach (var ticket in forSlot)
            {
                var line = order.Lines.FirstOrDefault(l => l.Id == ticket.OrderLineId);
                if (line is null)
                {
                    return Result<IReadOnlyList<ReturnedTicket>>.Failure(RefundErrors.TicketsNotOnOrder);
                }

                // The frozen unit price, never a current one (invariant 4). A line of four at 25.00
                // refunds 25.00 per ticket even if the product now sells at 30.00.
                priced.Add(new ReturnedTicket(
                    ticket.Id, ticket.SlotId, line.HoldId, line.UnitPrice, fee.Value));
            }
        }

        return Result<IReadOnlyList<ReturnedTicket>>.Success(priced);
    }

    /// <summary>Returns the refunded units to their pools, when the slot is still ahead.</summary>
    /// <remarks>
    /// Spec section 11 returns inventory "if the slot is still in the future". Past that, the
    /// seat could not be resold anyway, and crediting the pool would overstate what the venue
    /// actually has left for a slot that has already run.
    /// </remarks>
    private async Task ReturnInventoryAsync(
        Order order,
        IReadOnlyList<Ticket> selected,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        foreach (var line in order.Lines)
        {
            var units = selected.Count(t => t.OrderLineId == line.Id);
            if (units == 0)
            {
                continue;
            }

            var slot = await slots.GetAsync(line.SlotId, cancellationToken).ConfigureAwait(false);
            if (slot is null || slot.StartsAt <= now)
            {
                continue;
            }

            await inventory
                .ReturnSoldUnitsInTransactionAsync(
                    line.HoldId,
                    order.OrganizationId,
                    units,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
