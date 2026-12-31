using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>Maps refunds onto their wire shape.</summary>
public static class RefundMapping
{
    /// <summary>Renders one refund.</summary>
    /// <param name="refund">The refund.</param>
    /// <param name="currency">The order's currency code.</param>
    /// <returns>Its wire representation.</returns>
    public static RefundResponse ToResponse(Refund refund, string currency)
    {
        ArgumentNullException.ThrowIfNull(refund);

        var resolved = Currency.FromCode(currency);

        return new RefundResponse(
            refund.Id,
            refund.OrderId,
            refund.Status,
            MoneyDto.From(Money.Of(refund.Amount, resolved.Value)),
            MoneyDto.From(Money.Of(refund.Fee, resolved.Value)),
            [.. refund.Tickets.Select(t => t.TicketId)],
            refund.Reason,
            refund.CreatedAt,
            refund.SettledAt,
            refund.FailureReason);
    }
}
