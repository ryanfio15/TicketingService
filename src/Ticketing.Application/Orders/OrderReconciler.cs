using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Payments;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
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
/// <param name="gateway">The provider, asked what really happened.</param>
/// <param name="outbox">Events published after the commit that produced them.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="timeProvider">The clock.</param>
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
public sealed class OrderReconciler(
    IOrderRepository orders,
    IPaymentRepository payments,
    IInventoryRepository inventory,
    IPaymentGateway gateway,
    IOutbox outbox,
    TicketIssuer ticketIssuer,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Examines orders left pending longer than a grace period.</summary>
    /// <param name="pendingFor">How long an order may sit pending before being examined.</param>
    /// <param name="batchSize">Most orders to examine in one pass.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the pass did.</returns>
    public async Task<ReconciliationResult> ReconcileAsync(
        TimeSpan pendingFor,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        var stale = await orders
            .ListStalePendingAsync(now - pendingFor, batchSize, cancellationToken)
            .ConfigureAwait(false);

        var confirmed = 0;
        var expired = 0;
        var unavailable = 0;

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

        return new ReconciliationResult(stale.Count, confirmed, expired, unavailable);
    }

    private async Task<OrderStatus?> ReconcileOneAsync(
        Order order,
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
            return await ExpireAsync(order, cancellationToken).ConfigureAwait(false);
        }

        var status = await gateway
            .GetStatusAsync(payment.ProviderRef, cancellationToken)
            .ConfigureAwait(false);

        if (status.IsFailure)
        {
            // The provider is unreachable. Nothing is changed: guessing in either direction is
            // worse than leaving the order pending for another pass. Expiring a paid order would
            // release seats someone owns; confirming an unpaid one would give tickets away.
            return null;
        }

        return status.Value switch
        {
            PaymentStatus.Succeeded => await ApplyLatePaymentAsync(order, payment, now, cancellationToken)
                .ConfigureAwait(false),

            // Still genuinely pending at the provider: the buyer has not finished. Left alone
            // until the holds lapse, at which point a later pass expires it.
            PaymentStatus.Pending => null,

            _ => await ExpireAsync(order, cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// Applies a payment the API never heard about, retaking the inventory if it can.
    /// </summary>
    /// <remarks>
    /// Spec section 9's late-payment rule: "Try to re-take the inventory with the atomic hold
    /// statement. If it's gone, refund automatically, set RefundedUnavailable and notify. Never
    /// oversell to keep a payment."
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

        if (!converted)
        {
            var amount = Money.Of(payment.Amount, Currency.FromCode(payment.Currency).Value);

            var refunded = await gateway
                .RefundAsync(payment.ProviderRef, amount, $"unavailable-{order.Id}", cancellationToken)
                .ConfigureAwait(false);

            if (refunded.IsFailure)
            {
                // Leave it pending and try again. A buyer charged for a seat they cannot have is
                // not a state to walk away from.
                return null;
            }

            payment.Refund(payment.Amount);
            order.MarkRefundedUnavailable();
            outbox.Queue(order.OrganizationId, "order.refunded_unavailable", OrderEvent(order));

            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return OrderStatus.RefundedUnavailable;
        }

        order.Confirm(now);

        // The reconciler is the third place an order can be confirmed, so it issues tickets too
        // (spec section 9 step 6). Without this, an order recovered from a lost webhook would be
        // Confirmed with nothing to scan -- the exact failure the reconciler exists to prevent.
        await ticketIssuer.IssueForAsync(order, now, cancellationToken).ConfigureAwait(false);

        outbox.Queue(order.OrganizationId, "order.confirmed", OrderEvent(order));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return OrderStatus.Confirmed;
    }

    private async Task<OrderStatus?> ExpireAsync(Order order, CancellationToken cancellationToken)
    {
        // The holds are released rather than left to lapse, so the seats go back on sale now
        // instead of at the end of their window.
        foreach (var line in order.Lines)
        {
            await inventory
                .ReleaseHoldAsync(line.HoldId, order.OrganizationId, cancellationToken)
                .ConfigureAwait(false);
        }

        var expired = order.Expire();
        if (expired.IsFailure)
        {
            return null;
        }

        outbox.Queue(order.OrganizationId, "order.expired", OrderEvent(order));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return OrderStatus.Expired;
    }

    private static string OrderEvent(Order order) =>
        $$"""
        {"orderId":"{{order.Id}}","organizationId":"{{order.OrganizationId}}","total":{{order.Total.ToString(CultureInfo.InvariantCulture)}},"currency":"{{order.Currency}}","status":"{{order.Status}}"}
        """;
}
