using System.Globalization;
using Microsoft.Extensions.Logging;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Payments;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Application.Orders;

/// <summary>What one reconciliation pass did.</summary>
/// <param name="Examined">How many stale orders were looked at.</param>
/// <param name="Confirmed">How many turned out to be paid after all.</param>
/// <param name="Expired">How many were abandoned and released.</param>
/// <param name="Unavailable">How many were paid but could no longer be seated.</param>
public sealed record ReconciliationResult(
    int Examined,
    int Confirmed,
    int Expired,
    int Unavailable);

/// <summary>
/// Finishes orders the happy path left behind (docs/design/phase1.md section 9).
/// </summary>
/// <param name="orders">Order persistence.</param>
/// <param name="payments">Payment persistence.</param>
/// <param name="inventory">Hold conversion, for a payment that turns out to have succeeded.</param>
/// <param name="holds">Holds wherever their event is, to release what an abandoned order kept.</param>
/// <param name="gateway">The provider, asked what really happened.</param>
/// <param name="settlement">Returns a payment that arrived too late.</param>
/// <param name="outbox">Events published after the commit that produced them.</param>
/// <param name="ticketIssuer">Issues the admissions a confirmed order bought.</param>
/// <param name="splitOrders">Finishes orders whose events are on several databases.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// Two of spec section 9's failure cases have no other answer. "Webhook never arrives" would
/// otherwise leave an order pending forever with its inventory held; "API instance crashes
/// mid-step" would leave whatever the crash interrupted. The reconciler asks the provider what
/// actually happened and applies it.
/// </para>
/// <para>
/// It is the only component that treats the provider, not this database, as the source of truth
/// about money. Everywhere else the API records what it believes; here it checks.
/// </para>
/// </remarks>
public sealed partial class OrderReconciler(
    IOrderRepository orders,
    IPaymentRepository payments,
    IInventoryRepository inventory,
    EventHolds holds,
    IPaymentGateway gateway,
    RefundSettlement settlement,
    IOutbox outbox,
    TicketIssuer ticketIssuer,
    SplitOrderService splitOrders,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    ILogger<OrderReconciler> logger)
{
    /// <summary>Examines orders left pending longer than a grace period.</summary>
    /// <param name="pendingFor">How long an order may sit pending before being examined.</param>
    /// <param name="batchSize">Most orders to load at a time.</param>
    /// <param name="maxBatches">Most batches to work through in one pass.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the pass did.</returns>
    public async Task<ReconciliationResult> ReconcileAsync(
        TimeSpan pendingFor,
        int batchSize,
        int maxBatches,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        var examined = 0;
        var confirmed = 0;
        var expired = 0;
        var unavailable = 0;
        DateTimeOffset? after = null;

        for (var batch = 0; batch < maxBatches; batch++)
        {
            var stale = await orders
                .ListStalePendingAsync(now - pendingFor, after, batchSize, cancellationToken)
                .ConfigureAwait(false);

            foreach (var order in stale)
            {
                var outcome = await ReconcileOneAsync(order, now, cancellationToken)
                    .ConfigureAwait(false);

                switch (outcome)
                {
                    case OrderStatus.Confirmed:
                        confirmed++;
                        break;
                    case OrderStatus.Expired:
                        expired++;
                        break;
                    case OrderStatus.RefundedUnavailable:
                        unavailable++;
                        break;
                    default:
                        break;
                }
            }

            examined += stale.Count;

            if (stale.Count < batchSize)
            {
                break;
            }

            after = stale[^1].CreatedAt;
        }

        return new ReconciliationResult(examined, confirmed, expired, unavailable);
    }

    private async Task<OrderStatus?> ReconcileOneAsync(
        Order order,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!await splitOrders.IsSplitAsync(order, cancellationToken).ConfigureAwait(false))
        {
            return await ReconcileOneAsync(order, isSplit: false, now, cancellationToken)
                .ConfigureAwait(false);
        }

        if (await splitOrders.HasBegunAsync(order, cancellationToken).ConfigureAwait(false))
        {
            // Paid, and already being finished by the job for these orders.
            return null;
        }

        try
        {
            return await ReconcileOneAsync(order, isSplit: true, now, cancellationToken)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // One event's database being down must not stop every order after this one.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            SplitOrderSkipped(logger, order.Id, ex);

            return null;
        }
    }

    private async Task<OrderStatus?> ReconcileOneAsync(
        Order order,
        bool isSplit,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var payment = await payments
            .GetByOrderAsync(order.Id, cancellationToken)
            .ConfigureAwait(false);

        if (payment is null)
        {
            // Checkout committed the order but never got an intent back -- the provider was
            // unreachable, or the instance died between the two. There is no payment to ask
            // about, so the order is abandoned and its units go back.
            return await ExpireAsync(order, payment, now, cancellationToken).ConfigureAwait(false);
        }

        var status = await gateway
            .GetStatusAsync(payment.ProviderRef, cancellationToken)
            .ConfigureAwait(false);

        if (status is { IsSuccess: true, Value: PaymentStatus.Pending })
        {
            // The buyer has not finished. While their units are held they still can.
            if (!await holds.HaveLapsedAsync(order, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            // The units have gone, so the payment is withdrawn before the order is expired.
            // Expiring it first would leave a payment open for an order that no longer exists.
            // The buyer may have paid a moment ago, in which case this answers Succeeded.
            status = await gateway
                .CancelIntentAsync(payment.ProviderRef, cancellationToken)
                .ConfigureAwait(false);
        }

        if (status.IsFailure)
        {
            // The provider is unreachable. Nothing is changed: guessing in either direction is
            // worse than leaving the order pending for another pass. Expiring a paid order would
            // release seats someone owns; confirming an unpaid one would give tickets away.
            return null;
        }

        return status.Value switch
        {
            PaymentStatus.Succeeded when isSplit => await ApplyToSplitOrderAsync(
                order, payment, now, cancellationToken).ConfigureAwait(false),

            PaymentStatus.Succeeded => await ApplyLatePaymentAsync(order, payment, now, cancellationToken)
                .ConfigureAwait(false),

            // The provider is still processing it and would not cancel. The next pass asks again.
            PaymentStatus.Pending => null,

            _ => await ExpireAsync(order, payment, now, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>Applies a payment the API never heard about to an order that spans databases.</summary>
    private async Task<OrderStatus?> ApplyToSplitOrderAsync(
        Order order,
        Payment payment,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        payment.Succeed(now);
        splitOrders.Begin(order, now);

        if (!await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await splitOrders.ContinueAsync(order, cancellationToken).ConfigureAwait(false);

        return order.Status == OrderStatus.PartiallyRefunded ? OrderStatus.Confirmed : order.Status;
    }

    /// <summary>
    /// Applies a payment the API never heard about, retaking the inventory if it can.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Spec section 9's late-payment rule: "Try to re-take the inventory with the atomic hold
    /// statement. If it's gone, refund automatically, set RefundedUnavailable and notify. Never
    /// oversell to keep a payment."
    /// </para>
    /// <para>
    /// A hold that will not convert is not proof that the units are gone: they may already have
    /// been sold to this very order, by a webhook running at the same moment or by one that died
    /// before saving. Both are answered by finishing the sale. If the webhook is still running,
    /// the order's row version lets only one of the two commit, and the other writes nothing.
    /// </para>
    /// </remarks>
    private async Task<OrderStatus?> ApplyLatePaymentAsync(
        Order order,
        Payment payment,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        payment.Succeed(now);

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

        // Asked before the gateway is called, because a refund is the one step that losing a
        // concurrency check afterwards cannot undo.
        if (!converted
            && !await inventory.AreHoldsConvertedAsync(order, cancellationToken).ConfigureAwait(false))
        {
            var refunded = await settlement
                .ReturnUnusedAsync(
                    payment,
                    $"unavailable-{order.Id}",
                    "Paid after the held tickets were gone.",
                    cancellationToken)
                .ConfigureAwait(false);

            if (refunded.IsFailure)
            {
                // Leave it pending and try again. A buyer charged for a seat they cannot have is
                // not a state to walk away from.
                return null;
            }

            order.MarkRefundedUnavailable();
            outbox.Queue(
                order.OrganizationId,
                "order.refunded_unavailable",
                OrderEvent(order),
                EventAudience.Sale(order.ChannelId));

            return await CommitAsync(OrderStatus.RefundedUnavailable, cancellationToken)
                .ConfigureAwait(false);
        }

        order.Confirm(now);

        // The reconciler is the third place an order can be confirmed, so it issues tickets too
        // (spec section 9 step 6). Without this, an order recovered from a lost webhook would be
        // Confirmed with nothing to scan -- the exact failure the reconciler exists to prevent.
        await ticketIssuer.IssueForAsync(order, now, cancellationToken).ConfigureAwait(false);

        outbox.Queue(
            order.OrganizationId,
            "order.confirmed",
            OrderEvent(order),
            EventAudience.Sale(order.ChannelId));

        return await CommitAsync(OrderStatus.Confirmed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Commits one order's outcome, or reports nothing when a webhook got there first.</summary>
    /// <remarks>
    /// Losing is ordinary here, and must not throw: that would abandon every order after this one
    /// in the batch over a sale that is already settled.
    /// </remarks>
    private async Task<OrderStatus?> CommitAsync(
        OrderStatus outcome,
        CancellationToken cancellationToken) =>
        await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false)
            ? outcome
            : null;

    private async Task<OrderStatus?> ExpireAsync(
        Order order,
        Payment? payment,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The holds are released rather than left to lapse, so the seats go back on sale now
        // instead of at the end of their window.
        foreach (var line in order.Lines)
        {
            await holds
                .ReleaseAsync(line.SlotId, line.HoldId, order.OrganizationId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (await inventory.AreHoldsConvertedAsync(order, cancellationToken).ConfigureAwait(false))
        {
            // A payment landed after the provider was asked, and its webhook has already sold
            // the units to this order. Expiring it now would keep the buyer's money and give
            // them nothing. The next pass sees the payment and finishes the sale if need be.
            return null;
        }

        var expired = order.Expire();
        if (expired.IsFailure)
        {
            return null;
        }

        if (payment?.Status == PaymentStatus.Pending)
        {
            payment.Fail("abandoned", now);
        }

        outbox.Queue(
            order.OrganizationId,
            "order.expired",
            OrderEvent(order),
            EventAudience.Sale(order.ChannelId));

        return await CommitAsync(OrderStatus.Expired, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(
        EventId = 1511,
        Level = LogLevel.Warning,
        Message = "Could not reconcile order {OrderId}, which spans databases. The next pass tries again.")]
    private static partial void SplitOrderSkipped(ILogger logger, Guid orderId, Exception exception);

    private static string OrderEvent(Order order) =>
        $$"""
        {"orderId":"{{order.Id}}","organizationId":"{{order.OrganizationId}}","total":{{order.Total.ToString(CultureInfo.InvariantCulture)}},"currency":"{{order.Currency}}","status":"{{order.Status}}"}
        """;
}
