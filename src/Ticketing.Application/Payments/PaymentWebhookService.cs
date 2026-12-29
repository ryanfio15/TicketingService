using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Orders;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Application.Payments;

/// <summary>
/// Handles a payment provider's webhook (docs/design/phase1.md section 9, step 6).
/// </summary>
/// <param name="gateway">The provider adapter, which verifies the signature.</param>
/// <param name="inbox">Received events, for deduplication.</param>
/// <param name="payments">Payment persistence.</param>
/// <param name="orders">Order persistence.</param>
/// <param name="inventory">Hold conversion.</param>
/// <param name="outbox">Events published after the commit that produced them.</param>
/// <param name="exchanges">Exchange lookup, for a top-up.</param>
/// <param name="exchangeService">Applies an exchange once its top-up is paid.</param>
/// <param name="settlement">Returns a payment that arrived too late.</param>
/// <param name="ticketIssuer">Issues the admissions a confirmed order bought.</param>
/// <param name="splitOrders">Finishes orders whose events are on several databases.</param>
/// <param name="router">Finds the database holding what is asked for.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// <para>
/// This is the step that turns money into tickets, and it runs with no authenticated tenant: the
/// provider proves itself with a signature, and which organization the event concerns is whatever
/// the resolved payment says. Both cross-tenant reads it makes are documented at their definitions.
/// </para>
/// <para>
/// Providers deliver at least once, so the same event will sometimes arrive twice. The inbox's
/// unique index on <c>(Provider, EventId)</c> is what makes the second delivery a no-op rather
/// than a second confirmation with a second set of tickets.
/// </para>
/// </remarks>
public sealed class PaymentWebhookService(
    IPaymentGateway gateway,
    IInboxRepository inbox,
    IPaymentRepository payments,
    IOrderRepository orders,
    IInventoryRepository inventory,
    IOutbox outbox,
    IExchangeRepository exchanges,
    ExchangeService exchangeService,
    RefundSettlement settlement,
    TicketIssuer ticketIssuer,
    SplitOrderService splitOrders,
    IShardRouter router,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Verifies, records and applies a provider event.</summary>
    /// <param name="body">The raw request body, exactly as received.</param>
    /// <param name="headers">The request headers, including the signature.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// Success once the event has been applied or recognised as a duplicate, or
    /// <see cref="PaymentErrors.WebhookSignatureInvalid"/>.
    /// </returns>
    /// <remarks>
    /// Returning a failure makes the endpoint answer non-2xx, which makes the provider retry. That
    /// is deliberate for a transient fault and wrong for a bad signature, so the signature failure
    /// is the one case that must not look retryable — the caller maps it to 400.
    /// </remarks>
    public async Task<Result> HandleAsync(
        string body,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        var parsed = gateway.VerifyAndParseWebhook(body, headers);
        if (parsed.IsFailure)
        {
            // Never process an unverified event. Without this check, anyone who learns the
            // endpoint can confirm their own order without paying.
            return Result.Failure(parsed.Error);
        }

        // Before the inbox row, which has to commit with the payment it is about.
        if (parsed.Value.OrderId is { } orderId)
        {
            await router.RouteToAsync(orderId, cancellationToken).ConfigureAwait(false);
        }
        else if (parsed.Value.ProviderRef.Length > 0)
        {
            await router
                .RouteToHolderAsync(
                    ShardRecord.PaymentRef, parsed.Value.ProviderRef, cancellationToken)
                .ConfigureAwait(false);
        }

        var received = InboxMessage.Receive(
            gateway.Provider,
            parsed.Value.EventId,
            parsed.Value.EventType,
            body,
            timeProvider.GetUtcNow());

        if (received.IsFailure)
        {
            return Result.Failure(received.Error);
        }

        var (message, isNew) = await inbox
            .ReceiveAsync(received.Value, cancellationToken)
            .ConfigureAwait(false);

        if (!isNew && message.IsProcessed)
        {
            // Already applied. Answering success stops the provider retrying something that is
            // done, and converting the holds a second time would sell the units twice.
            return Result.Success();
        }

        var applied = await ApplyAsync(parsed.Value, cancellationToken).ConfigureAwait(false);

        if (applied.IsFailure)
        {
            message.MarkFailed(applied.Error.Code);
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return Result.Failure(applied.Error);
        }

        if (!applied.Value)
        {
            // Another delivery of this event applied it first, so nothing was written and the
            // entities this request loaded are still staged with changes that already lost their
            // concurrency check. Marking the inbox row here would save those too and throw again
            // -- which is exactly how the first attempt at this fix turned a 500 into a 412. The
            // winner marked the row processed; this delivery has nothing left to do.
            return Result.Success();
        }

        message.MarkProcessed(timeProvider.GetUtcNow());
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    private async Task<Result<bool>> ApplyAsync(
        WebhookEvent webhookEvent,
        CancellationToken cancellationToken)
    {
        var payment = await payments
            .GetByProviderRefAsync(gateway.Provider, webhookEvent.ProviderRef, cancellationToken)
            .ConfigureAwait(false);

        if (payment is null)
        {
            // An event for a payment this API never created. Treated as handled rather than
            // retried: the provider would otherwise redeliver forever, and there is nothing here
            // that could ever match it.
            return Result<bool>.Success(true);
        }

        var order = await orders
            .GetCrossTenantAsync(payment.OrderId, cancellationToken)
            .ConfigureAwait(false);

        if (order is null)
        {
            return Result<bool>.Failure(OrderErrors.NotFound);
        }

        var now = timeProvider.GetUtcNow();

        if (payment.Purpose == PaymentPurpose.ExchangeTopUp)
        {
            // A different thing entirely from the original sale. Confirming the order here would
            // try to confirm something already confirmed; what this event settles is the
            // difference on an exchange, and applying it is spec section 11 step 4.
            return await ApplyExchangeTopUpAsync(payment, webhookEvent, now, cancellationToken)
                .ConfigureAwait(false);
        }

        if (webhookEvent.Status != PaymentStatus.Succeeded)
        {
            // Spec section 9: a decline leaves the order PendingPayment so the buyer can retry
            // while the holds last. Nothing is released here -- releasing would hand their seats
            // to someone else while they reach for another card.
            var failed = payment.Fail(webhookEvent.FailureReason, now);
            if (failed.IsFailure)
            {
                return Result<bool>.Failure(failed.Error);
            }

            return Result<bool>.Success(
                await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false));
        }

        if (await splitOrders.IsSplitAsync(order, cancellationToken).ConfigureAwait(false))
        {
            return await ApplyToSplitOrderAsync(order, payment, now, cancellationToken)
                .ConfigureAwait(false);
        }

        if (order.Status == OrderStatus.Confirmed)
        {
            // Already applied. The inbox stops a provider's *retry* of one event, but not two
            // distinct events that both say the payment succeeded, and this path must be
            // idempotent on its own: without this guard the holds are already Converted, so
            // ConvertHoldAsync answers false, the code below reads that as "the units are gone"
            // and refunds a perfectly healthy confirmed sale at the provider before failing to
            // mark the order. Money moved on a good order, which is the worst outcome available
            // here.
            //
            // Issuance is re-run because it is idempotent and cheap, and it closes the gap where
            // a crash between confirmation and issuance would otherwise leave a confirmed order
            // with nothing to scan.
            await ticketIssuer.IssueForAsync(order, now, cancellationToken).ConfigureAwait(false);

            return Result<bool>.Success(
                await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false));
        }

        var succeeded = payment.Succeed(now);
        if (succeeded.IsFailure)
        {
            return Result<bool>.Failure(succeeded.Error);
        }

        // The holds are converted before the order is confirmed, because conversion is the step
        // that can legitimately fail: a late payment may arrive after the sweep took the units
        // back. Confirming first and then discovering that would leave a confirmed order with no
        // inventory behind it.
        var converted = true;
        foreach (var line in order.Lines)
        {
            if (!await inventory
                    .ConvertHoldAsync(line.HoldId, order.OrganizationId, now, cancellationToken)
                    .ConfigureAwait(false))
            {
                converted = false;
            }
        }

        if (!converted && await inventory.AreHoldsConvertedAsync(order, cancellationToken)
                .ConfigureAwait(false))
        {
            // Another delivery of this event converted the holds a moment ago, so the sale
            // stands and this one has nothing to do. ConvertHoldAsync answers false for both
            // "the units are gone" and "somebody else already took them for this very order",
            // and treating the second as the first refunds a perfectly good sale -- which is
            // what this path did until a concurrent-duplicate test caught it. Checked *before*
            // the gateway is called, because a refund is the one step that cannot be undone by
            // losing a concurrency check afterwards.
            return Result<bool>.Success(false);
        }

        if (!converted)
        {
            // Spec section 9's late-webhook case: "If it's gone, refund automatically, set
            // RefundedUnavailable and notify. Never oversell to keep a payment."
            return await RefundUnavailableAsync(order, payment, cancellationToken)
                .ConfigureAwait(false);
        }

        var confirmed = order.Confirm(now);
        if (confirmed.IsFailure)
        {
            return Result<bool>.Failure(confirmed.Error);
        }

        // Spec section 9 step 6 issues tickets in this transaction, alongside the payment, the
        // hold conversion and the confirmation. Not from a consumer of the event below: that
        // would leave a window in which a buyer holds a confirmed order with nothing to scan.
        // Idempotent, because a redelivered webhook or the reconciler can reach this twice.
        await ticketIssuer.IssueForAsync(order, now, cancellationToken).ConfigureAwait(false);

        // Queued inside the same transaction as the confirmation, so there is no state where an
        // order is confirmed but nothing downstream was ever told (invariant 5).
        outbox.Queue(
            order.OrganizationId,
            "order.confirmed",
            OrderEvent(order),
            EventAudience.Sale(order.ChannelId));

        // TrySave, not Save. Two deliveries of one event arriving together both pass the status
        // check above before either commits, so the loser's UPDATE matches no rows. That is not
        // a stale ETag to report as 500 -- it means the other delivery confirmed this order a
        // millisecond ago, and answering anything but success makes the provider redeliver
        // forever. Observed in a real Stripe run, not theorised.
        return Result<bool>.Success(
            await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Records the payment of an order that spans databases, and sells what it can now.</summary>
    /// <remarks>
    /// The provider is told it worked as soon as the payment and the work still to do are saved. The
    /// worker finishes whatever this request does not get to.
    /// </remarks>
    private async Task<Result<bool>> ApplyToSplitOrderAsync(
        Order order,
        Payment payment,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!await splitOrders.HasBegunAsync(order, cancellationToken).ConfigureAwait(false))
        {
            var succeeded = payment.Succeed(now);
            if (succeeded.IsFailure)
            {
                return Result<bool>.Failure(succeeded.Error);
            }

            splitOrders.Begin(order, now);

            if (!await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false))
            {
                return Result<bool>.Success(false);
            }
        }

        await splitOrders.ContinueAsync(order, cancellationToken).ConfigureAwait(false);

        return Result<bool>.Success(true);
    }

    /// <summary>Settles the difference on an exchange and applies it.</summary>
    /// <remarks>
    /// A decline leaves the exchange <c>AwaitingPayment</c> rather than cancelling it, so the
    /// buyer can retry on the same intent while the target hold lasts. Paying after that returns
    /// the money and cancels the exchange, and the buyer keeps the original admissions.
    /// </remarks>
    private async Task<Result<bool>> ApplyExchangeTopUpAsync(
        Payment payment,
        WebhookEvent webhookEvent,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (payment.ExchangeId is not { } exchangeId)
        {
            return Result<bool>.Failure(PaymentErrors.Incomplete);
        }

        if (webhookEvent.Status != PaymentStatus.Succeeded)
        {
            var failed = payment.Fail(webhookEvent.FailureReason, now);

            return failed.IsFailure
                ? Result<bool>.Failure(failed.Error)
                : Result<bool>.Success(
                    await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false));
        }

        var exchange = await exchanges
            .GetCrossTenantAsync(exchangeId, cancellationToken)
            .ConfigureAwait(false);

        if (exchange is null)
        {
            return Result<bool>.Failure(ExchangeErrors.NotFound);
        }

        return await exchangeService
            .SettleTopUpAsync(exchange, payment, cancellationToken)
            .ConfigureAwait(false);
    }
    private async Task<Result<bool>> RefundUnavailableAsync(
        Order order,
        Payment payment,
        CancellationToken cancellationToken)
    {
        var refunded = await settlement
            .ReturnUnusedAsync(
                payment,
                // Keyed on the order so a retry of this path refunds once, not twice.
                $"unavailable-{order.Id}",
                "Paid after the held tickets were gone.",
                cancellationToken)
            .ConfigureAwait(false);

        if (refunded.IsFailure)
        {
            // Left unprocessed on purpose: the provider retries the webhook, and this path runs
            // again. The alternative -- marking it handled -- would leave a buyer charged for a
            // seat they cannot have, with nothing scheduled to notice.
            return Result<bool>.Failure(refunded.Error);
        }

        var marked = order.MarkRefundedUnavailable();
        if (marked.IsFailure)
        {
            return Result<bool>.Failure(marked.Error);
        }

        outbox.Queue(
            order.OrganizationId,
            "order.refunded_unavailable",
            OrderEvent(order),
            EventAudience.Sale(order.ChannelId));

        // Also a lost-race candidate: two late deliveries can both reach the refund path.
        return Result<bool>.Success(
            await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false));
    }

    private static string OrderEvent(Order order) =>
        $$"""
        {"orderId":"{{order.Id}}","organizationId":"{{order.OrganizationId}}","total":{{order.Total.ToString(CultureInfo.InvariantCulture)}},"currency":"{{order.Currency}}","status":"{{order.Status}}"}
        """;
}
