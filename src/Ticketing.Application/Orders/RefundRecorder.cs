using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Messaging;
using Ticketing.Domain.Common;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>Records that part of an order goes back to the buyer, with its event and audit entry.</summary>
/// <param name="refunds">Refund persistence.</param>
/// <param name="outbox">Events published after the commit that produced them.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class RefundRecorder(
    IRefundRepository refunds,
    IOutbox outbox,
    IAuditLog auditLog,
    TimeProvider timeProvider)
{
    /// <summary>Stages a refund. The caller commits it, and then settles it with the provider.</summary>
    /// <param name="order">The order, which is changed too.</param>
    /// <param name="amount">What goes back.</param>
    /// <param name="fee">What was kept.</param>
    /// <param name="reason">Why.</param>
    /// <param name="actor">Who decided it.</param>
    /// <param name="ticketIds">The tickets it is for. None when they were never issued.</param>
    /// <returns>The refund, or an error with nothing staged.</returns>
    public Result<Refund> Record(
        Order order,
        decimal amount,
        decimal fee,
        string? reason,
        string actor,
        IEnumerable<Guid> ticketIds)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(ticketIds);

        var refund = Refund.Record(
            order.OrganizationId,
            order.Id,
            reason,
            amount,
            fee,
            order.Currency,
            actor,
            timeProvider.GetUtcNow());

        if (refund.IsFailure)
        {
            return refund;
        }

        var applied = order.Refund(amount);
        if (applied.IsFailure)
        {
            return Result<Refund>.Failure(applied.Error);
        }

        foreach (var ticketId in ticketIds)
        {
            refund.Value.Include(ticketId);
        }

        refunds.Add(refund.Value);

        var refunded = RefundEvent(refund.Value, order);

        outbox.Queue(
            order.OrganizationId, "order.refunded", refunded, EventAudience.Sale(order.ChannelId));

        auditLog.RecordFor(
            order.OrganizationId,
            actor,
            nameof(Refund),
            refund.Value.Id.ToString(),
            "Refunded",
            after: refunded);

        return refund;
    }

    internal static string RefundEvent(Refund refund, Order order) =>
        $$"""
        {"refundId":"{{refund.Id}}","orderId":"{{order.Id}}","organizationId":"{{order.OrganizationId}}","amount":{{refund.Amount.ToString(CultureInfo.InvariantCulture)}},"fee":{{refund.Fee.ToString(CultureInfo.InvariantCulture)}},"currency":"{{refund.Currency}}","status":"{{refund.Status}}"}
        """;
}
