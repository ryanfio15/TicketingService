using System.Globalization;
using System.Text.Json;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Messaging;
using Ticketing.Domain.Common;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Application.Orders;

/// <summary>Records how an exchange ended, on the order's database. The caller commits.</summary>
/// <param name="refunds">Refund persistence, for a cheaper replacement.</param>
/// <param name="settlement">Returns a top-up that cannot be used.</param>
/// <param name="outbox">Events, in the same transaction (invariant 5).</param>
/// <param name="auditLog">Sensitive actions are audited (invariant 9).</param>
/// <param name="currentActor">Who is asking.</param>
public sealed class ExchangeRecorder(
    IRefundRepository refunds,
    RefundSettlement settlement,
    IOutbox outbox,
    IAuditLog auditLog,
    ICurrentActor currentActor)
{
    /// <summary>Stages an exchange whose tickets have been replaced.</summary>
    /// <param name="exchange">The exchange.</param>
    /// <param name="order">Its order, which gains a line.</param>
    /// <param name="lineId">The id the replacements were issued with as their line.</param>
    /// <param name="replacements">The new tickets.</param>
    /// <param name="now">The current time.</param>
    /// <returns>The refund to send after the commit, null when nothing is owed, or an error.</returns>
    public Result<Refund?> Apply(
        Exchange exchange,
        Order order,
        Guid lineId,
        IReadOnlyList<Guid> replacements,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentNullException.ThrowIfNull(order);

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
            $$"""{"exchangedFrom":"{{exchange.Id}}"}""",
            lineId);

        if (line.IsFailure)
        {
            return Result<Refund?>.Failure(line.Error);
        }

        var added = order.AddExchangedLines([line.Value], exchange.Difference);
        if (added.IsFailure)
        {
            return Result<Refund?>.Failure(added.Error);
        }

        var applied = exchange.Apply(now);
        if (applied.IsFailure)
        {
            return Result<Refund?>.Failure(applied.Error);
        }

        var refund = RecordRefund(exchange, order, now);
        if (refund.IsFailure)
        {
            return refund;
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

        return refund;
    }

    /// <summary>Stages the end of an exchange that can no longer happen, and returns its top-up.</summary>
    /// <param name="exchange">The exchange, not applied.</param>
    /// <param name="order">Its order.</param>
    /// <param name="topUp">What was paid for it, marked succeeded, or null when nothing was owed.</param>
    /// <param name="why">What stopped it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Success, or the provider's error with nothing staged, which is worth trying again.</returns>
    /// <remarks>The original admissions are untouched, so the buyer keeps what they had.</remarks>
    public async Task<Result> CallOffAsync(
        Exchange exchange,
        Order order,
        Payment? topUp,
        Error why,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(why);

        if (topUp is not null)
        {
            var refund = await settlement
                .ReturnUnusedAsync(
                    topUp,
                    $"unavailable-{exchange.Id}",
                    $"Exchange {exchange.Id} could not be completed.",
                    cancellationToken)
                .ConfigureAwait(false);

            if (refund.IsFailure)
            {
                return Result.Failure(refund.Error);
            }

            outbox.Queue(
                exchange.OrganizationId,
                WebhookEventTypes.OrderRefunded,
                RefundRecorder.RefundEvent(refund.Value, order),
                EventAudience.Sale(order.ChannelId));
        }

        exchange.Cancel(why.Message);

        return Result.Success();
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

    private static string ExchangeEvent(Exchange exchange, IReadOnlyList<Guid> issuedTicketIds) =>
        $$"""
        {"exchangeId":"{{exchange.Id}}","orderId":"{{exchange.OrderId}}","organizationId":"{{exchange.OrganizationId}}","surrenderedTicketIds":{{JsonSerializer.Serialize(exchange.Surrendered.Select(t => t.TicketId))}},"issuedTicketIds":{{JsonSerializer.Serialize(issuedTicketIds)}},"targetSlotId":"{{exchange.TargetSlotId}}","quantity":{{exchange.Quantity}},"difference":{{exchange.Difference.ToString(CultureInfo.InvariantCulture)}},"currency":"{{exchange.Currency}}","status":"{{exchange.Status}}"}
        """;
}
