using System.Globalization;
using System.Text.Json;
using Ticketing.Application.Common;
using Ticketing.Application.Pricing;
using Ticketing.Contracts;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Application.Orders;

/// <summary>Maps orders onto their wire shape.</summary>
/// <remarks>
/// Hand-written, per CLAUDE.md. The only interesting part is the breakdown: it is read back from
/// the stored JSON rather than recomputed, because recomputing it would defeat the point of
/// freezing it (invariant 4).
/// </remarks>
public static class OrderMapping
{
    /// <summary>Maps an order and its payment onto the response shape.</summary>
    /// <param name="order">The order.</param>
    /// <param name="payment">Its payment, or null when no intent exists yet.</param>
    /// <returns>The response.</returns>
    public static OrderResponse ToResponse(Order order, Payment? payment)
    {
        ArgumentNullException.ThrowIfNull(order);

        return new OrderResponse(
            order.Id,
            order.Status,
            [.. order.Lines.Select(ToLineResponse)],
            Money(order.Total, order.Currency),
            Money(order.RefundedAmount, order.Currency),
            order.RequiresTaxReview,
            order.CreatedAt,
            order.ConfirmedAt,
            payment is null
                ? null
                : new OrderPaymentResponse(
                    payment.Provider,
                    payment.Status,
                    Money(payment.Amount, payment.Currency),
                    payment.FailureReason),
            ETag.Format(order.RowVersion));
    }

    private static OrderLineResponse ToLineResponse(OrderLine line) => new(
        line.Id,
        line.SlotId,
        line.TicketTypeId,
        line.Quantity,
        Money(line.UnitPrice, line.Currency),
        Money(line.LineTotal, line.Currency),
        ReadBreakdown(line.Breakdown));

    /// <summary>
    /// Reads the frozen breakdown back, tolerating anything unreadable.
    /// </summary>
    /// <remarks>
    /// An order whose breakdown cannot be parsed must still be readable: a support agent looking
    /// at a years-old order needs its total and status even if a long-ago serialisation turns out
    /// to be unreadable by today's code. The amounts on the line itself are the authority for a
    /// refund, not this.
    /// </remarks>
    private static List<PriceComponentResponse> ReadBreakdown(string breakdown)
    {
        try
        {
            return JsonSerializer.Deserialize<List<PriceComponentResponse>>(breakdown, JsonOptions)
                ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static MoneyDto Money(decimal amount, string currency) =>
        new(amount.ToString("0.00", CultureInfo.InvariantCulture), currency);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
