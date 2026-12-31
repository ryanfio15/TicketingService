using System.Globalization;
using System.Text.Json;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Auditing;
using Ticketing.Application.Common;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Payments;
using Ticketing.Application.Pricing;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Application.Orders;

/// <summary>
/// The checkout saga: cart to order to payment intent (docs/design/phase1.md section 9).
/// </summary>
/// <param name="carts">Cart persistence.</param>
/// <param name="orders">Order persistence.</param>
/// <param name="payments">Payment persistence.</param>
/// <param name="inventory">Hold conversion, for a free order.</param>
/// <param name="holds">Hold verification and extension, wherever the event is.</param>
/// <param name="quotes">Re-pricing at checkout.</param>
/// <param name="promoCodes">Limited promo codes, taken before the order is saved.</param>
/// <param name="router">Says whether an event is on the order's own shard.</param>
/// <param name="shards">Reaches the ones that are not.</param>
/// <param name="splitOrders">Finishes a free order whose events are on several databases.</param>
/// <param name="gateway">The payment provider.</param>
/// <param name="outbox">Events published after the commit that produced them.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// <para>
/// A saga rather than a transaction, because the payment provider cannot join one. Each step
/// commits on its own and each failure has a defined compensating step, so nothing is left
/// half-done (spec section 9).
/// </para>
/// <para>
/// The order of the steps is the design, and each ordering choice is about which failure is
/// survivable. Holds are verified and extended before the order is written, because an order
/// whose holds expire seconds later is worse than an extension that happened for an order that
/// was never created. The payment intent is created after the order commits, because an intent
/// for an order that does not exist is unreconcilable, whereas an order with no intent is simply
/// an order the buyer has not paid for yet — which the reconciler and the expiry sweep both know
/// how to finish.
/// </para>
/// </remarks>
public sealed class CheckoutService(
    ICartRepository carts,
    IOrderRepository orders,
    IPaymentRepository payments,
    IInventoryRepository inventory,
    EventHolds holds,
    QuoteService quotes,
    PromoCodeUses promoCodes,
    IShardRouter router,
    IShardRunner shards,
    SplitOrderService splitOrders,
    IPaymentGateway gateway,
    IOutbox outbox,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    TicketIssuer ticketIssuer,
    ITenantContext tenantContext,
    TimeProvider timeProvider,
    CheckoutOptions checkoutOptions)
{
    /// <summary>Turns a cart into an order and starts its payment.</summary>
    /// <param name="cartId">The cart to check out.</param>
    /// <param name="request">
    /// Which payment surface the caller wants. Null, or empty, asks for a client secret; return
    /// URLs ask for the provider's hosted page instead (ADR 0032).
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The order with either the provider's client secret or a URL to send the shopper to, or a
    /// conflict.
    /// </returns>
    public async Task<Result<CheckoutResponse>> CheckoutAsync(
        Guid cartId,
        CheckoutRequest? request,
        CancellationToken cancellationToken)
    {
        // Checked before the cart is even read, so a misconfigured storefront is told what is wrong
        // without an order being created, holds being extended or a provider being called. The
        // check is cheap and the failure is permanent: retrying with the same URL cannot succeed.
        var returnUrls = ReturnUrlsFor(request);
        if (returnUrls.IsFailure)
        {
            return Result<CheckoutResponse>.Failure(returnUrls.Error);
        }

        var cart = await carts.GetAsync(cartId, cancellationToken).ConfigureAwait(false);
        if (cart is null)
        {
            return Result<CheckoutResponse>.Failure(CartErrors.NotFound);
        }

        // A cart that already became an order answers with that order. A client retrying with a
        // fresh idempotency key would otherwise check the same held units out twice, and the
        // honest reply is the order it already has rather than a refusal it cannot act on.
        if (cart.Status == CartStatus.CheckedOut)
        {
            var existing = await orders.GetByCartAsync(cartId, cancellationToken).ConfigureAwait(false);

            return existing is null
                ? Result<CheckoutResponse>.Failure(CartErrors.NotOpen)
                : Result<CheckoutResponse>.Success(await DescribeAsync(existing, null, null, cancellationToken)
                    .ConfigureAwait(false));
        }

        if (cart.Status != CartStatus.Open)
        {
            return Result<CheckoutResponse>.Failure(CartErrors.NotOpen);
        }

        if (cart.Items.Count == 0)
        {
            return Result<CheckoutResponse>.Failure(CartErrors.Empty);
        }

        var now = timeProvider.GetUtcNow();

        // Step 1: every hold must still be protecting its units. Checked before anything is
        // written, because a lapsed hold means the inventory has already gone back on sale and
        // the buyer must add the items again rather than be sold something nobody is holding.
        foreach (var item in cart.Items)
        {
            var hold = await holds
                .FindAsync(item.SlotId, item.HoldId, cart.OrganizationId, cancellationToken)
                .ConfigureAwait(false);

            if (hold is null || hold.Status != HoldStatus.Active)
            {
                return Result<CheckoutResponse>.Failure(OrderErrors.HoldLapsed);
            }
        }

        // Step 2: price the basket again. Spec section 9 refuses rather than silently charging a
        // new figure, so a rule that expired between adding the items and paying for them is the
        // buyer's decision to make, not ours.
        var quote = await quotes
            .QuoteAsync(
                new QuoteRequest(
                    [.. cart.Items.Select(i => new QuoteLineRequest(i.SlotId, i.TicketTypeId, i.Quantity))],
                    CustomerReference: cart.CustomerReference),
                cancellationToken)
            .ConfigureAwait(false);

        if (quote.IsFailure)
        {
            return Result<CheckoutResponse>.Failure(quote.Error);
        }

        var quotedTotal = decimal.Parse(
            quote.Value.Total.Amount, CultureInfo.InvariantCulture);

        var cartTotal = cart.Items.Sum(i => i.QuotedUnitAmount * i.Quantity);

        if (quotedTotal != cartTotal)
        {
            return Result<CheckoutResponse>.Failure(OrderErrors.PriceChanged);
        }

        // Step 3: extend the holds to cover the payment step. Best effort: an already-extended
        // hold refuses a second extension by design, and a checkout retried after a lost response
        // must not fail because the first attempt already did this.
        foreach (var item in cart.Items)
        {
            await holds
                .ExtendAsync(
                    item.SlotId,
                    item.HoldId,
                    now.AddMinutes(Hold.CheckoutHoldMinutes),
                    now,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // Step 4: freeze the prices onto the order (invariant 4) and commit, together with the
        // cart's transition and the outbox event, in one transaction.
        var lines = new List<OrderLine>(cart.Items.Count);

        foreach (var item in cart.Items)
        {
            var priced = quote.Value.Lines.First(
                l => l.SlotId == item.SlotId && l.TicketTypeId == item.TicketTypeId);

            var line = OrderLine.Freeze(
                item.SlotId,
                item.TicketTypeId,
                item.HoldId,
                item.Quantity,
                decimal.Parse(priced.UnitPrice.Amount, CultureInfo.InvariantCulture),
                decimal.Parse(priced.LineTotal.Amount, CultureInfo.InvariantCulture),
                priced.UnitPrice.Currency,
                JsonSerializer.Serialize(priced.Breakdown, JsonOptions));

            if (line.IsFailure)
            {
                return Result<CheckoutResponse>.Failure(line.Error);
            }

            lines.Add(line.Value);
        }

        var order = Order.Create(
            tenantContext.OrganizationId,
            cart.Id,
            cart.ChannelId,
            cart.CustomerReference,
            quote.Value.Total.Currency,
            lines,
            now,
            // ADR 0005: a fallback-priced order is flagged for a finance review. It is not a
            // fulfilment hold -- the tickets are issued either way.
            requiresTaxReview: quote.Value.TaxSource == TaxSource.ConfiguredRateFallback);

        if (order.IsFailure)
        {
            return Result<CheckoutResponse>.Failure(order.Error);
        }

        var checkedOut = cart.CheckOut(order.Value.Id);
        if (checkedOut.IsFailure)
        {
            return Result<CheckoutResponse>.Failure(checkedOut.Error);
        }

        orders.Add(order.Value);

        // Spec section 7: a code's use count is consumed with the same conditional update as
        // inventory. Taken here, keyed by the order, so a retried checkout takes one use and not
        // two -- and refused if the code ran out while the buyer was deciding.
        var consumed = await TryTakePromoCodesAsync(cart, order.Value, cancellationToken)
            .ConfigureAwait(false);

        if (!consumed)
        {
            // Reported as a price change rather than a new error shape. The buyer's total really
            // has moved -- the discount is gone -- and PRICE_CHANGED is the contract that already
            // tells a client to re-read the cart and decide again (spec section 9). The order and
            // cart changes are abandoned because nothing has been committed yet.
            return Result<CheckoutResponse>.Failure(OrderErrors.PriceChanged);
        }

        auditLog.Record(
            nameof(Order),
            order.Value.Id.ToString(),
            "OrderCreated",
            after: OrderSnapshot(order.Value));

        // A free order has nothing to pay, so spec section 9 skips the provider entirely and
        // confirms inside this transaction. Asking a payment provider for a zero-amount intent is
        // both pointless and, for most providers, an error.
        var isFree = order.Value.Total == 0m;
        var isSplit = await splitOrders.IsSplitAsync(order.Value, cancellationToken).ConfigureAwait(false);

        if (isFree && !isSplit)
        {
            var confirmed = order.Value.Confirm(now);
            if (confirmed.IsFailure)
            {
                return Result<CheckoutResponse>.Failure(confirmed.Error);
            }

            // Same transaction as the confirmation, per spec section 9 step 6. A zero-total
            // order confirms here rather than on a webhook, so this is the second place
            // issuance has to happen -- and the reason it lives behind TicketIssuer instead of
            // being inlined in either.
            await ticketIssuer.IssueForAsync(order.Value, now, cancellationToken)
                .ConfigureAwait(false);

            outbox.Queue(
                order.Value.OrganizationId,
                "order.confirmed",
                OrderEvent(order.Value),
                EventAudience.Sale(order.Value.ChannelId));
        }
        else
        {
            outbox.Queue(
                order.Value.OrganizationId,
                "order.created",
                OrderEvent(order.Value),
                EventAudience.Sale(order.Value.ChannelId));

            if (isFree)
            {
                // Its events are in several databases, so they are sold one by one after this commit,
                // exactly as if the order had just been paid.
                splitOrders.Begin(order.Value, now);
            }
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (isFree && isSplit)
        {
            await splitOrders.ContinueAsync(order.Value, cancellationToken).ConfigureAwait(false);

            return Result<CheckoutResponse>.Success(
                await DescribeAsync(order.Value, null, null, cancellationToken).ConfigureAwait(false));
        }

        if (isFree)
        {
            // Converting the holds happens after the commit for the same reason it does on the
            // webhook path: it is conditional SQL on its own connection, and an order confirmed
            // with unconverted holds is recoverable by the reconciler, whereas converted holds
            // with no order is not.
            await ConvertHoldsAsync(order.Value, cancellationToken).ConfigureAwait(false);

            return Result<CheckoutResponse>.Success(
                await DescribeAsync(order.Value, null, null, cancellationToken).ConfigureAwait(false));
        }

        // Step 5: ask the provider to start the payment, keyed by the order id so a retry returns
        // the same one rather than a second the buyer could also pay (spec section 9).
        //
        // Which surface collects the card is the caller's choice and changes nothing after this
        // point: both branches store the payment intent's reference, so the webhook, the
        // reconciler, refunds and the settlement comparison never learn which was used (ADR 0032).
        var started = returnUrls.Value is { } urls
            ? await StartHostedAsync(order.Value, urls, cancellationToken).ConfigureAwait(false)
            : await StartEmbeddedAsync(order.Value, cancellationToken).ConfigureAwait(false);

        if (started.IsFailure)
        {
            // The order stands, in PendingPayment, with its holds live. The client can retry
            // checkout and get the same order, and the expiry sweep tidies up if they do not.
            // Failing the request without unwinding the order is the right trade: unwinding would
            // mean releasing inventory the buyer may be about to pay for.
            return Result<CheckoutResponse>.Failure(started.Error);
        }

        var payment = Payment.Start(
            tenantContext.OrganizationId,
            order.Value.Id,
            gateway.Provider,
            started.Value.ProviderRef,
            order.Value.Total,
            order.Value.Currency,
            now);

        if (payment.IsFailure)
        {
            return Result<CheckoutResponse>.Failure(payment.Error);
        }

        payments.Add(payment.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<CheckoutResponse>.Success(
            await DescribeAsync(
                    order.Value,
                    started.Value.ClientSecret,
                    started.Value.RedirectUrl,
                    cancellationToken)
                .ConfigureAwait(false));
    }

    /// <summary>What a started payment gives back, whichever surface started it.</summary>
    /// <param name="ProviderRef">The payment intent's reference, stored either way.</param>
    /// <param name="ClientSecret">Set when the caller collects the card itself.</param>
    /// <param name="RedirectUrl">Set when the provider hosts the page.</param>
    private readonly record struct StartedPayment(
        string ProviderRef,
        string? ClientSecret,
        string? RedirectUrl);

    private async Task<Result<StartedPayment>> StartEmbeddedAsync(
        Order order,
        CancellationToken cancellationToken)
    {
        var intent = await gateway
            .CreateIntentAsync(order, order.Id.ToString(), cancellationToken)
            .ConfigureAwait(false);

        return intent.IsFailure
            ? Result<StartedPayment>.Failure(intent.Error)
            : Result<StartedPayment>.Success(
                new StartedPayment(intent.Value.ProviderRef, intent.Value.ClientSecret, null));
    }

    private async Task<Result<StartedPayment>> StartHostedAsync(
        Order order,
        CheckoutReturnUrls urls,
        CancellationToken cancellationToken)
    {
        var session = await gateway
            .CreateCheckoutSessionAsync(order, urls, order.Id.ToString(), cancellationToken)
            .ConfigureAwait(false);

        return session.IsFailure
            ? Result<StartedPayment>.Failure(session.Error)
            : Result<StartedPayment>.Success(
                new StartedPayment(session.Value.ProviderRef, null, session.Value.RedirectUrl));
    }

    /// <summary>Reads the caller's return URLs, refusing any origin nobody configured.</summary>
    /// <returns>
    /// The URLs when a hosted page was asked for, null when it was not, or
    /// <see cref="PaymentErrors.ReturnUrlNotAllowed"/>.
    /// </returns>
    /// <remarks>
    /// Both URLs are required together. A hosted page with no cancel URL strands a shopper who
    /// changes their mind at the provider, with an order and live holds this storefront never
    /// mentions again.
    /// </remarks>
    private Result<CheckoutReturnUrls?> ReturnUrlsFor(CheckoutRequest? request)
    {
        if (request is null || !request.WantsHostedPage)
        {
            return Result<CheckoutReturnUrls?>.Success(null);
        }

        return checkoutOptions.Allows(request.SuccessUrl)
               && checkoutOptions.Allows(request.CancelUrl)
            ? Result<CheckoutReturnUrls?>.Success(
                new CheckoutReturnUrls(request.SuccessUrl!, request.CancelUrl!))
            : Result<CheckoutReturnUrls?>.Failure(PaymentErrors.ReturnUrlNotAllowed);
    }

    /// <summary>Takes one use of whichever limited promo codes the order's events have, if any.</summary>
    /// <remarks>
    /// All or none: codes live with their event, and each use commits by itself, so when one has run out
    /// the ones already taken are given back.
    /// </remarks>
    private async Task<bool> TryTakePromoCodesAsync(
        Cart cart,
        Order order,
        CancellationToken cancellationToken)
    {
        var events = cart.Items
            .Select(item => item.SlotId)
            .GroupBy(RoutedId.SliceOf)
            .Select(slice => slice.ToList())
            .ToList();

        var asked = new List<Guid>(events.Count);

        foreach (var slotIds in events)
        {
            asked.Add(slotIds[0]);

            var taken = await WithPromoCodesAsync(
                slotIds[0],
                (uses, token) => uses.TryTakeAsync(slotIds, order.Id, cart.CustomerReference, token),
                cancellationToken).ConfigureAwait(false);

            if (taken)
            {
                continue;
            }

            foreach (var slotId in asked)
            {
                await WithPromoCodesAsync(
                    slotId, (uses, token) => uses.ReturnAsync(order.Id, token), cancellationToken)
                    .ConfigureAwait(false);
            }

            return false;
        }

        return true;
    }

    private async Task<T> WithPromoCodesAsync<T>(
        Guid slotId,
        Func<PromoCodeUses, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken) =>
        await router.IsHereAsync(slotId, cancellationToken).ConfigureAwait(false)
            ? await work(promoCodes, cancellationToken).ConfigureAwait(false)
            : await shards.RunNearAsync(slotId, work, cancellationToken).ConfigureAwait(false);

    /// <summary>Moves an order's held units to sold.</summary>
    /// <param name="order">The confirmed order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when every hold converted.</returns>
    /// <remarks>
    /// Returns false when a hold had already lapsed, which spec section 9's late-payment case
    /// turns into an automatic refund. Never oversells to keep a payment.
    /// </remarks>
    internal async Task<bool> ConvertHoldsAsync(Order order, CancellationToken cancellationToken)
    {
        var allConverted = true;

        foreach (var line in order.Lines)
        {
            var converted = await inventory
                .ConvertHoldAsync(
                    line.HoldId,
                    order.OrganizationId,
                    timeProvider.GetUtcNow(),
                    cancellationToken)
                .ConfigureAwait(false);

            if (!converted)
            {
                allConverted = false;
            }
        }

        return allConverted;
    }

    private async Task<CheckoutResponse> DescribeAsync(
        Order order,
        string? clientSecret,
        string? redirectUrl,
        CancellationToken cancellationToken)
    {
        var payment = await payments.GetByOrderAsync(order.Id, cancellationToken)
            .ConfigureAwait(false);

        return new CheckoutResponse(
            OrderMapping.ToResponse(order, payment), clientSecret, redirectUrl);
    }

    private static string OrderSnapshot(Order order) =>
        $$"""
        {"total":{{order.Total.ToString(CultureInfo.InvariantCulture)}},"currency":"{{order.Currency}}","status":"{{order.Status}}","lines":{{order.Lines.Count}}}
        """;

    private static string OrderEvent(Order order) =>
        $$"""
        {"orderId":"{{order.Id}}","organizationId":"{{order.OrganizationId}}","total":{{order.Total.ToString(CultureInfo.InvariantCulture)}},"currency":"{{order.Currency}}","status":"{{order.Status}}"}
        """;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
