using System.Globalization;
using System.Text.Json;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Common;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Payments;
using Ticketing.Application.Pricing;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Application.Orders;

/// <summary>
/// Moving admissions between slots (docs/design/phase1.md section 11).
/// </summary>
/// <remarks>
/// Spec section 11's four steps. The order of the first two is what protects the buyer: the
/// target units are held <em>before</em> anything is priced or surrendered, so an exchange that
/// cannot be satisfied returns a 409 with the original tickets untouched. Giving up the old
/// admissions first would leave a buyer with neither when the target turns out to be full.
/// </remarks>
/// <param name="orders">Order lookup.</param>
/// <param name="tickets">Ticket persistence.</param>
/// <param name="exchanges">Exchange persistence.</param>
/// <param name="payments">Payment persistence, for a top-up.</param>
/// <param name="refunds">Refund persistence, for a cheaper replacement.</param>
/// <param name="settlement">Sends a recorded refund to the provider.</param>
/// <param name="authority">How much the caller's role may give back.</param>
/// <param name="slots">Slot lookup.</param>
/// <param name="products">Product lookup, for the exchange fee.</param>
/// <param name="inventory">Holds and counter movements.</param>
/// <param name="quotes">Prices the replacement admissions.</param>
/// <param name="gateway">The payment provider.</param>
/// <param name="outbox">Events, in the same transaction (invariant 5).</param>
/// <param name="auditLog">Sensitive actions are audited (invariant 9).</param>
/// <param name="currentActor">Who is asking.</param>
/// <param name="router">Finds the database holding what is asked for.</param>
/// <param name="unitOfWork">Commits each step.</param>
/// <param name="timeProvider">Clock.</param>
public sealed class ExchangeService(
    IOrderRepository orders,
    ITicketRepository tickets,
    IExchangeRepository exchanges,
    IPaymentRepository payments,
    IRefundRepository refunds,
    RefundSettlement settlement,
    IRefundAuthority authority,
    ISlotRepository slots,
    IProductRepository products,
    IInventoryRepository inventory,
    QuoteService quotes,
    IPaymentGateway gateway,
    IOutbox outbox,
    IAuditLog auditLog,
    ICurrentActor currentActor,
    IShardRouter router,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Starts an exchange, applying it immediately when nothing is owed.</summary>
    /// <param name="orderId">The order being exchanged against.</param>
    /// <param name="request">Which tickets, and what to move them to.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The exchange. <c>Applied</c> when it needed no money; <c>AwaitingPayment</c> with a client
    /// secret when the buyer owes the difference.
    /// </returns>
    public async Task<Result<ExchangeResponse>> StartAsync(
        Guid orderId,
        ExchangeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TicketIds is not { Count: > 0 })
        {
            return Result<ExchangeResponse>.Failure(ExchangeErrors.NoTickets);
        }

        var order = await orders.GetAsync(orderId, cancellationToken).ConfigureAwait(false);
        if (order is null)
        {
            return Result<ExchangeResponse>.Failure(OrderErrors.NotFound);
        }

        var issued = await tickets.ListByOrderAsync(orderId, cancellationToken).ConfigureAwait(false);
        var requested = request.TicketIds.Distinct().ToList();
        var surrendered = issued.Where(t => requested.Contains(t.Id)).ToList();

        if (surrendered.Count != requested.Count)
        {
            return Result<ExchangeResponse>.Failure(ExchangeErrors.TicketsNotOnOrder);
        }

        foreach (var ticket in surrendered)
        {
            var exchangeable = ticket.CheckExchangeable();
            if (exchangeable.IsFailure)
            {
                return Result<ExchangeResponse>.Failure(exchangeable.Error);
            }
        }

        // The old tickets are given up and the new ones issued in one transaction.
        if (!await router.IsHereAsync(request.TargetSlotId, cancellationToken).ConfigureAwait(false))
        {
            return Result<ExchangeResponse>.Failure(ExchangeErrors.TargetElsewhere);
        }

        var target = await slots
            .GetAsync(request.TargetSlotId, cancellationToken)
            .ConfigureAwait(false);

        if (target is null)
        {
            return Result<ExchangeResponse>.Failure(OrderErrors.NotFound);
        }

        var product = await products
            .GetAsync(target.ProductId, cancellationToken)
            .ConfigureAwait(false);

        if (product is null)
        {
            return Result<ExchangeResponse>.Failure(OrderErrors.NotFound);
        }

        // Step 1: hold the target units first, with the ordinary atomic statement. Nothing about
        // the original tickets changes until this succeeds.
        var pool = await inventory
            .FindPoolAsync(request.TargetSlotId, null, cancellationToken)
            .ConfigureAwait(false);

        if (pool is null)
        {
            return Result<ExchangeResponse>.Failure(ExchangeErrors.TargetUnavailable);
        }

        var now = timeProvider.GetUtcNow();

        var hold = Hold.Place(
            order.OrganizationId,
            pool.PoolId,
            request.TargetSlotId,
            request.TargetTicketTypeId,
            surrendered.Count,
            now,
            now.AddMinutes(Hold.CheckoutHoldMinutes));

        if (hold.IsFailure)
        {
            return Result<ExchangeResponse>.Failure(hold.Error);
        }

        var placed = await inventory
            .PlaceHoldAsync(hold.Value, cancellationToken)
            .ConfigureAwait(false);

        if (placed is null)
        {
            // Spec section 11 step 1: "If there's no inventory, return 409; the original tickets
            // are untouched." Nothing has been written at this point, so that is automatic.
            return Result<ExchangeResponse>.Failure(ExchangeErrors.TargetUnavailable);
        }

        // Step 2: price the replacements today, and compare with what was paid.
        var quote = await quotes
            .QuoteAsync(
                new QuoteRequest([
                    new QuoteLineRequest(
                        request.TargetSlotId,
                        request.TargetTicketTypeId,
                        surrendered.Count),
                ]),
                cancellationToken)
            .ConfigureAwait(false);

        if (quote.IsFailure)
        {
            return Result<ExchangeResponse>.Failure(quote.Error);
        }

        var surrenderedValue = SurrenderedValue(order, surrendered);
        var replacementValue = decimal.Parse(
            quote.Value.Total.Amount, CultureInfo.InvariantCulture);

        var exchange = Exchange.Start(
            order.OrganizationId,
            order.Id,
            request.TargetSlotId,
            request.TargetTicketTypeId,
            placed.HoldId,
            surrendered.Count,
            surrenderedValue,
            replacementValue,
            product.ExchangeFee,
            order.Currency,
            currentActor.ActorId,
            now);

        if (exchange.IsFailure)
        {
            return Result<ExchangeResponse>.Failure(exchange.Error);
        }

        if (exchange.Value.Difference < 0m && !authority.MayApprove(-exchange.Value.Difference))
        {
            // The same limit as a refund, or an exchange would be the way around it.
            await inventory
                .ReleaseHoldAsync(placed.HoldId, order.OrganizationId, cancellationToken)
                .ConfigureAwait(false);

            return Result<ExchangeResponse>.Failure(RefundErrors.ExceedsAuthority);
        }

        foreach (var ticket in surrendered)
        {
            exchange.Value.Surrender(ticket.Id);
        }

        exchanges.Add(exchange.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Step 3. Owing nothing is the common case and finishes here, as does being owed money;
        // owing it hands the buyer back to the payment saga and finishes on the webhook.
        if (exchange.Value.Difference <= 0m)
        {
            var applied = await ApplyAsync(exchange.Value, cancellationToken).ConfigureAwait(false);

            return applied.IsFailure
                ? Result<ExchangeResponse>.Failure(applied.Error)
                : Result<ExchangeResponse>.Success(applied.Value);
        }

        return await RequestTopUpAsync(exchange.Value, order, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Applies an exchange whose money is settled (spec section 11 step 4).</summary>
    /// <param name="exchange">The exchange to apply.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The applied exchange.</returns>
    /// <remarks>
    /// Called either directly, when nothing was owed, or from the webhook when a top-up settles.
    /// Idempotent at the aggregate, so a redelivered event cannot issue a second set of
    /// admissions.
    /// </remarks>
    public async Task<Result<ExchangeResponse>> ApplyAsync(
        Exchange exchange,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exchange);

        if (exchange.Status == ExchangeStatus.Applied)
        {
            var existing = await IssuedTicketIdsAsync(exchange, cancellationToken)
                .ConfigureAwait(false);

            return Result<ExchangeResponse>.Success(
                ToResponse(exchange, existing, clientSecret: null));
        }

        var order = await orders
            .GetCrossTenantAsync(exchange.OrderId, cancellationToken)
            .ConfigureAwait(false);

        if (order is null)
        {
            return Result<ExchangeResponse>.Failure(OrderErrors.NotFound);
        }

        var now = timeProvider.GetUtcNow();

        var surrendered = await tickets
            .ListByOrderCrossTenantAsync(exchange.OrderId, cancellationToken)
            .ConfigureAwait(false);

        var giving = surrendered
            .Where(t => exchange.Surrendered.Any(s => s.TicketId == t.Id))
            .ToList();

        // A buyer can take a while to pay a top-up, and use, refund or exchange the ticket
        // meanwhile. Checked before anything is changed.
        foreach (var ticket in giving)
        {
            var exchangeable = ticket.CheckExchangeable();
            if (exchangeable.IsFailure)
            {
                return Result<ExchangeResponse>.Failure(exchangeable.Error);
            }
        }

        var target = await slots
            .GetCrossTenantAsync(exchange.TargetSlotId, cancellationToken)
            .ConfigureAwait(false);

        if (target is null)
        {
            return Result<ExchangeResponse>.Failure(OrderErrors.NotFound);
        }

        // The new hold becomes a sale, then the old units go back to their own pools. Both are
        // conditional statements on their own connections, as everywhere else.
        var converted = await inventory
            .ConvertHoldAsync(exchange.HoldId, exchange.OrganizationId, now, cancellationToken)
            .ConfigureAwait(false);

        if (converted)
        {
            foreach (var sold in order.Lines.Where(l => giving.Exists(t => t.OrderLineId == l.Id)))
            {
                await inventory
                    .ReturnSoldUnitsAsync(
                        sold.HoldId,
                        exchange.OrganizationId,
                        giving.Count(t => t.OrderLineId == sold.Id),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            // Never oversell to keep a payment (spec section 9). A hold already converted is not
            // that: an earlier attempt sold the units to this exchange and died before saving, and
            // it returned the old ones too.
            var hold = await inventory
                .FindHoldAsync(exchange.HoldId, exchange.OrganizationId, cancellationToken)
                .ConfigureAwait(false);

            if (hold?.Status != HoldStatus.Converted)
            {
                return Result<ExchangeResponse>.Failure(ExchangeErrors.TargetUnavailable);
            }
        }

        foreach (var ticket in giving)
        {
            ticket.MarkExchanged(now);
        }

        var unitPrice = exchange.Quantity == 0
            ? 0m
            : decimal.Round(exchange.ReplacementValue / exchange.Quantity, 2);

        var line = OrderLine.Freeze(
            exchange.TargetSlotId,
            exchange.TargetTicketTypeId,
            exchange.HoldId,
            exchange.Quantity,
            unitPrice,
            exchange.ReplacementValue,
            exchange.Currency,
            $$"""{"exchangedFrom":"{{exchange.Id}}"}""");

        if (line.IsFailure)
        {
            return Result<ExchangeResponse>.Failure(line.Error);
        }

        var added = order.AddExchangedLines([line.Value], exchange.Difference);
        if (added.IsFailure)
        {
            return Result<ExchangeResponse>.Failure(added.Error);
        }

        var replacements = new List<Guid>();
        var validFrom = TicketIssuer.EntryOpensAt(target.StartsAt);

        for (var unit = 0; unit < exchange.Quantity; unit++)
        {
            var issuedFrom = giving.ElementAtOrDefault(unit)?.Id;

            var replacement = Ticket.Issue(
                exchange.OrganizationId,
                order.Id,
                line.Value.Id,
                exchange.TargetSlotId,
                exchange.TargetTicketTypeId,
                validFrom,
                target.EndsAt,
                now,
                exchangedFromTicketId: issuedFrom);

            if (replacement.IsFailure)
            {
                return Result<ExchangeResponse>.Failure(replacement.Error);
            }

            tickets.Add(replacement.Value);
            replacements.Add(replacement.Value.Id);
        }

        exchange.Apply(now);

        var refund = RecordRefund(exchange, order, now);
        if (refund.IsFailure)
        {
            return Result<ExchangeResponse>.Failure(refund.Error);
        }

        outbox.Queue(
            exchange.OrganizationId,
            WebhookEventTypes.TicketExchanged,
            ExchangeEvent(exchange, replacements),
            EventAudience.Sale(order.ChannelId));

        // Explicit tenant and actor: this runs from the provider webhook as often as from a
        // request, and that path has neither. Recording "payment-webhook" is more honest than
        // attributing it to whoever happens to be in ambient context.
        auditLog.RecordFor(
            exchange.OrganizationId,
            string.IsNullOrWhiteSpace(currentActor.ActorId) ? "payment-webhook" : currentActor.ActorId,
            nameof(Exchange),
            exchange.Id.ToString(),
            "Applied",
            after: ExchangeEvent(exchange, replacements));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // After the commit, like any refund: a crash here leaves it Pending, and the
        // reconciliation pass sends it.
        if (refund.Value is { } owed)
        {
            await settlement.SettleAsync(owed, cancellationToken).ConfigureAwait(false);
        }

        return Result<ExchangeResponse>.Success(
            ToResponse(exchange, replacements, clientSecret: null));
    }

    /// <summary>Acts on a top-up the provider says was paid.</summary>
    /// <param name="exchange">The exchange it pays for.</param>
    /// <param name="topUp">The payment.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// True once the exchange is applied or the money returned, false when something else did it
    /// first, or an error worth trying again.
    /// </returns>
    /// <remarks>Shared by the provider's webhook and the worker, which covers a lost webhook.</remarks>
    public async Task<Result<bool>> SettleTopUpAsync(
        Exchange exchange,
        Payment topUp,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentNullException.ThrowIfNull(topUp);

        if (exchange.Status == ExchangeStatus.Applied || topUp.Status == PaymentStatus.Refunded)
        {
            // Told again about a top-up already dealt with, either way.
            return Result<bool>.Success(true);
        }

        var succeeded = topUp.Succeed(timeProvider.GetUtcNow());
        if (succeeded.IsFailure)
        {
            return Result<bool>.Failure(succeeded.Error);
        }

        if (exchange.Status == ExchangeStatus.Cancelled)
        {
            // Given up as abandoned, and paid afterwards.
            return await CancelPaidAsync(
                    exchange, topUp, ExchangeErrors.TargetUnavailable, cancellationToken)
                .ConfigureAwait(false);
        }

        var applied = await ApplyAsync(exchange, cancellationToken).ConfigureAwait(false);

        if (applied.IsSuccess)
        {
            return Result<bool>.Success(true);
        }

        // The target's units are gone, or the tickets were used or refunded in the meantime.
        // Trying again cannot help, so the money goes back.
        return applied.Error == ExchangeErrors.TargetUnavailable
            || applied.Error == TicketErrors.AlreadyRedeemed
            || applied.Error == TicketErrors.NotExchangeable
                ? await CancelPaidAsync(exchange, topUp, applied.Error, cancellationToken)
                    .ConfigureAwait(false)
                : Result<bool>.Failure(applied.Error);
    }

    /// <summary>Calls off an exchange whose top-up was paid but which can no longer happen.</summary>
    /// <param name="exchange">The exchange, not applied.</param>
    /// <param name="topUp">The payment, marked succeeded.</param>
    /// <param name="why">What stopped it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// True once the money is returned, false when another delivery did it first, or the provider's
    /// error, so the event is delivered again.
    /// </returns>
    /// <remarks>The original admissions are untouched, so the buyer keeps what they had.</remarks>
    private async Task<Result<bool>> CancelPaidAsync(
        Exchange exchange,
        Payment topUp,
        Error why,
        CancellationToken cancellationToken)
    {

        var order = await orders
            .GetCrossTenantAsync(exchange.OrderId, cancellationToken)
            .ConfigureAwait(false);

        if (order is null)
        {
            return Result<bool>.Failure(OrderErrors.NotFound);
        }

        var refund = await settlement
            .ReturnUnusedAsync(
                topUp,
                $"unavailable-{exchange.Id}",
                $"Exchange {exchange.Id} could not be completed.",
                cancellationToken)
            .ConfigureAwait(false);

        if (refund.IsFailure)
        {
            return Result<bool>.Failure(refund.Error);
        }

        // Still held when it was the tickets, not the units, that stopped it.
        await inventory
            .ReleaseHoldAsync(exchange.HoldId, exchange.OrganizationId, cancellationToken)
            .ConfigureAwait(false);

        exchange.Cancel(why.Message);

        outbox.Queue(
            exchange.OrganizationId,
            WebhookEventTypes.OrderRefunded,
            RefundRecorder.RefundEvent(refund.Value, order),
            EventAudience.Sale(order.ChannelId));

        return Result<bool>.Success(
            await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Records what a cheaper replacement owes the buyer, if anything.</summary>
    /// <remarks>
    /// Names no tickets and leaves <c>Order.RefundedAmount</c> alone. The order's total has already
    /// come down by the same amount, so counting it as a refund too would take it off twice, in
    /// reports and in what may still be refunded.
    /// </remarks>
    private Result<Refund?> RecordRefund(Exchange exchange, Order order, DateTimeOffset now)
    {
        if (exchange.Difference >= 0m)
        {
            return Result<Refund?>.Success(null);
        }

        var refund = Refund.Record(
            exchange.OrganizationId,
            order.Id,
            $"Exchange {exchange.Id}",
            -exchange.Difference,
            fee: 0m,
            exchange.Currency,
            exchange.RequestedBy,
            now);

        if (refund.IsFailure)
        {
            return Result<Refund?>.Failure(refund.Error);
        }

        refunds.Add(refund.Value);

        outbox.Queue(
            exchange.OrganizationId,
            WebhookEventTypes.OrderRefunded,
            RefundRecorder.RefundEvent(refund.Value, order),
            EventAudience.Sale(order.ChannelId));

        auditLog.RecordFor(
            exchange.OrganizationId,
            exchange.RequestedBy,
            nameof(Refund),
            refund.Value.Id.ToString(),
            "Refunded",
            after: RefundRecorder.RefundEvent(refund.Value, order));

        return Result<Refund?>.Success(refund.Value);
    }

    private async Task<Result<ExchangeResponse>> RequestTopUpAsync(
        Exchange exchange,
        Order order,
        CancellationToken cancellationToken)
    {
        var currency = Currency.FromCode(exchange.Currency);
        var owed = Money.Of(exchange.Difference, currency.Value);

        var intent = await gateway
            // Keyed on the exchange, so a retried request reuses the same intent rather than
            // asking the buyer to pay twice.
            .CreateTopUpIntentAsync(
                exchange.OrganizationId,
                order.Id,
                owed,
                exchange.Id.ToString(),
                cancellationToken)
            .ConfigureAwait(false);

        if (intent.IsFailure)
        {
            return Result<ExchangeResponse>.Failure(intent.Error);
        }

        var payment = Payment.Start(
            exchange.OrganizationId,
            order.Id,
            gateway.Provider,
            intent.Value.ProviderRef,
            owed.Amount,
            exchange.Currency,
            timeProvider.GetUtcNow());

        if (payment.IsFailure)
        {
            return Result<ExchangeResponse>.Failure(payment.Error);
        }

        var marked = payment.Value.ForExchange(exchange.Id);
        if (marked.IsFailure)
        {
            return Result<ExchangeResponse>.Failure(marked.Error);
        }

        payments.Add(payment.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ExchangeResponse>.Success(
            ToResponse(exchange, [], intent.Value.ClientSecret));
    }

    private async Task<IReadOnlyList<Guid>> IssuedTicketIdsAsync(
        Exchange exchange,
        CancellationToken cancellationToken)
    {
        var all = await tickets
            .ListByOrderCrossTenantAsync(exchange.OrderId, cancellationToken)
            .ConfigureAwait(false);

        return [.. all.Where(t => t.SlotId == exchange.TargetSlotId).Select(t => t.Id)];
    }

    /// <summary>What the surrendered tickets were sold for, from their frozen lines.</summary>
    private static decimal SurrenderedValue(Order order, IReadOnlyList<Ticket> surrendered)
    {
        var total = 0m;

        foreach (var ticket in surrendered)
        {
            var line = order.Lines.FirstOrDefault(l => l.Id == ticket.OrderLineId);
            if (line is not null)
            {
                total += line.UnitPrice;
            }
        }

        return total;
    }

    private static ExchangeResponse ToResponse(
        Exchange exchange,
        IReadOnlyList<Guid> issuedTicketIds,
        string? clientSecret)
    {
        var currency = Currency.FromCode(exchange.Currency).Value;

        return new ExchangeResponse(
            exchange.Id,
            exchange.OrderId,
            exchange.Status,
            [.. exchange.Surrendered.Select(t => t.TicketId)],
            issuedTicketIds,
            exchange.TargetSlotId,
            exchange.Quantity,
            MoneyDto.From(Money.Of(exchange.Difference, currency)),
            MoneyDto.From(Money.Of(exchange.Fee, currency)),
            clientSecret,
            exchange.CreatedAt,
            exchange.AppliedAt);
    }

    private static string ExchangeEvent(Exchange exchange, List<Guid> issuedTicketIds) =>
        $$"""
        {"exchangeId":"{{exchange.Id}}","orderId":"{{exchange.OrderId}}","organizationId":"{{exchange.OrganizationId}}","surrenderedTicketIds":{{JsonSerializer.Serialize(exchange.Surrendered.Select(t => t.TicketId))}},"issuedTicketIds":{{JsonSerializer.Serialize(issuedTicketIds)}},"targetSlotId":"{{exchange.TargetSlotId}}","quantity":{{exchange.Quantity}},"difference":{{exchange.Difference.ToString(CultureInfo.InvariantCulture)}},"currency":"{{exchange.Currency}}","status":"{{exchange.Status}}"}
        """;
}
