using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Common;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Payments;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Common;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Orders;

/// <summary>Refunding named tickets (docs/design/phase1.md section 11).</summary>
/// <param name="orders">Order lookup.</param>
/// <param name="tickets">Ticket persistence.</param>
/// <param name="refunds">Refund persistence.</param>
/// <param name="payments">Payment lookup, for the provider reference.</param>
/// <param name="products">Product lookup, for the refund policy.</param>
/// <param name="slots">Slot lookup, for the cutoff.</param>
/// <param name="inventory">Returns units to the pool.</param>
/// <param name="gateway">The payment provider.</param>
/// <param name="outbox">Events, written in the same transaction (invariant 5).</param>
/// <param name="auditLog">Sensitive actions are audited (invariant 9).</param>
/// <param name="authority">What the caller's role may approve.</param>
/// <param name="currentActor">Who is asking.</param>
/// <param name="unitOfWork">Commits step one.</param>
/// <param name="timeProvider">Clock.</param>
public sealed class RefundService(
    IOrderRepository orders,
    ITicketRepository tickets,
    IRefundRepository refunds,
    IPaymentRepository payments,
    IProductRepository products,
    ISlotRepository slots,
    IInventoryRepository inventory,
    IPaymentGateway gateway,
    IOutbox outbox,
    IAuditLog auditLog,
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

        var issued = await tickets.ListByOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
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

        var policy = await ResolvePolicyAsync(order, selected, cancellationToken)
            .ConfigureAwait(false);

        if (policy.IsFailure)
        {
            return Result<RefundResponse>.Failure(policy.Error);
        }

        var (amount, fee) = policy.Value;

        if (!authority.MayApprove(amount))
        {
            return Result<RefundResponse>.Failure(RefundErrors.ExceedsAuthority);
        }

        var refund = Refund.Record(
            order.OrganizationId,
            order.Id,
            request.Reason,
            amount,
            fee,
            order.Currency,
            currentActor.ActorId,
            timeProvider.GetUtcNow());

        if (refund.IsFailure)
        {
            return Result<RefundResponse>.Failure(refund.Error);
        }

        var recordedAt = timeProvider.GetUtcNow();

        foreach (var ticket in selected)
        {
            var marked = ticket.MarkRefunded(recordedAt);
            if (marked.IsFailure)
            {
                return Result<RefundResponse>.Failure(marked.Error);
            }

            refund.Value.Include(ticket.Id);
        }

        var applied = order.Refund(amount);
        if (applied.IsFailure)
        {
            return Result<RefundResponse>.Failure(applied.Error);
        }

        refunds.Add(refund.Value);

        outbox.Queue(
            order.OrganizationId,
            "order.refunded",
            RefundEvent(refund.Value, order),
            EventAudience.Sale(order.ChannelId));

        auditLog.Record(
            nameof(Refund),
            refund.Value.Id.ToString(),
            "Refunded",
            after: RefundEvent(refund.Value, order));

        // Step one commits: tickets invalid, inventory returned, refund Pending, event queued.
        await ReturnInventoryAsync(order, selected, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Steps two and three. Deliberately after the commit, for the same reason checkout asks
        // for its payment intent after committing the order: a provider call inside the
        // transaction holds locks across a network round trip, and an unrecorded refund that the
        // provider has already paid is unrecoverable, whereas a Pending one is just unfinished.
        await SettleAsync(refund.Value, order, cancellationToken).ConfigureAwait(false);

        return Result<RefundResponse>.Success(RefundMapping.ToResponse(refund.Value, order.Currency));
    }

    private async Task SettleAsync(
        Refund refund,
        Order order,
        CancellationToken cancellationToken)
    {
        var payment = await payments
            .GetByOrderAsync(order.Id, cancellationToken)
            .ConfigureAwait(false);

        if (payment is null)
        {
            // A zero-total or OnAccount order never had a provider payment. Spec section 11:
            // no gateway is called and the credit appears in reconciliation instead.
            refund.Succeed(timeProvider.GetUtcNow());
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return;
        }

        var currency = Currency.FromCode(refund.Currency);
        var money = Money.Of(refund.Amount, currency.Value);

        var result = await gateway
            // The refund's own id, so retrying this step refunds once however many times it runs.
            .RefundAsync(payment.ProviderRef, money, refund.Id.ToString(), cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            refund.Fail(result.Error.Message);
            payment.Refund(0m);
        }
        else
        {
            refund.Succeed(timeProvider.GetUtcNow());
            payment.Refund(refund.Amount);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Works out what goes back, and what the policy keeps.</summary>
    private async Task<Result<(decimal Amount, decimal Fee)>> ResolvePolicyAsync(
        Order order,
        IReadOnlyList<Ticket> selected,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var gross = 0m;
        var fee = 0m;

        foreach (var ticket in selected)
        {
            var line = order.Lines.FirstOrDefault(l => l.Id == ticket.OrderLineId);
            if (line is null)
            {
                return Result<(decimal, decimal)>.Failure(RefundErrors.TicketsNotOnOrder);
            }

            var slot = await slots.GetAsync(ticket.SlotId, cancellationToken).ConfigureAwait(false);
            if (slot is null)
            {
                return Result<(decimal, decimal)>.Failure(OrderErrors.NotFound);
            }

            var product = await products
                .GetAsync(slot.ProductId, cancellationToken)
                .ConfigureAwait(false);

            if (product is null)
            {
                return Result<(decimal, decimal)>.Failure(OrderErrors.NotFound);
            }

            if (!product.IsRefundableAt(slot.StartsAt, now))
            {
                return Result<(decimal, decimal)>.Failure(RefundErrors.CutoffPassed);
            }

            // The frozen unit price, never a current one (invariant 4). A line of four at 25.00
            // refunds 25.00 per ticket even if the product now sells at 30.00.
            gross += line.UnitPrice;
            fee += product.RefundFee;
        }

        var net = gross - fee;

        return net <= 0m
            ? Result<(decimal, decimal)>.Failure(RefundErrors.AmountInvalid)
            : Result<(decimal, decimal)>.Success((net, fee));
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
                .ReturnSoldUnitsAsync(
                    line.HoldId,
                    order.OrganizationId,
                    units,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static string RefundEvent(Refund refund, Order order) =>
        $$"""
        {"refundId":"{{refund.Id}}","orderId":"{{order.Id}}","organizationId":"{{order.OrganizationId}}","amount":{{refund.Amount.ToString(CultureInfo.InvariantCulture)}},"fee":{{refund.Fee.ToString(CultureInfo.InvariantCulture)}},"currency":"{{refund.Currency}}","status":"{{refund.Status}}"}
        """;
}
