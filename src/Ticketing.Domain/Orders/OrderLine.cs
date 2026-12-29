using Ticketing.Domain.Common;

namespace Ticketing.Domain.Orders;

/// <summary>
/// One line of an order, with the price breakdown frozen at checkout
/// (docs/design/phase1.md sections 7 and 9).
/// </summary>
/// <remarks>
/// <para>
/// <strong>This is where CLAUDE.md invariant 4 lives.</strong> The breakdown is stored as the JSON
/// the pricing engine produced, and refunds work from these numbers rather than from today's
/// rules. An operator editing a discount next month changes future quotes; it must not change
/// what this buyer owed, and a refund recomputed from current rules would hand back a different
/// amount than was taken.
/// </para>
/// <para>
/// The breakdown is stored as text rather than as child rows because it is never queried, only
/// read back whole. Normalising it would buy query shapes nobody needs and would let a later
/// migration silently alter a historical price.
/// </para>
/// </remarks>
public sealed class OrderLine
{
    private OrderLine(
        Guid id,
        Guid slotId,
        Guid ticketTypeId,
        Guid holdId,
        int quantity,
        decimal unitPrice,
        decimal lineTotal,
        string currency,
        string breakdown)
    {
        Id = id;
        SlotId = slotId;
        TicketTypeId = ticketTypeId;
        HoldId = holdId;
        Quantity = quantity;
        UnitPrice = unitPrice;
        LineTotal = lineTotal;
        Currency = currency;
        Breakdown = breakdown;
    }

    private OrderLine()
    {
    }

    /// <summary>Identity.</summary>
    public Guid Id { get; private set; }

    /// <summary>The slot bought.</summary>
    public Guid SlotId { get; private set; }

    /// <summary>The admission category.</summary>
    public Guid TicketTypeId { get; private set; }

    /// <summary>
    /// The hold these units came from, kept so a late or failed payment can find them again.
    /// </summary>
    public Guid HoldId { get; private set; }

    /// <summary>How many units.</summary>
    public int Quantity { get; private set; }

    /// <summary>Frozen price of one unit.</summary>
    public decimal UnitPrice { get; private set; }

    /// <summary>Frozen total for the line.</summary>
    public decimal LineTotal { get; private set; }

    /// <summary>Currency of both amounts.</summary>
    public string Currency { get; private set; } = string.Empty;

    /// <summary>The frozen breakdown, as JSON, exactly as priced.</summary>
    public string Breakdown { get; private set; } = string.Empty;

    /// <summary>Freezes a priced line onto an order.</summary>
    /// <param name="slotId">The slot. Must not be empty.</param>
    /// <param name="ticketTypeId">The admission category. Must not be empty.</param>
    /// <param name="holdId">The hold the units came from. Must not be empty.</param>
    /// <param name="quantity">Units bought. Must be greater than zero.</param>
    /// <param name="unitPrice">Frozen unit price. Must not be negative.</param>
    /// <param name="lineTotal">Frozen line total. Must not be negative.</param>
    /// <param name="currency">Currency of both amounts.</param>
    /// <param name="breakdown">The frozen breakdown as JSON.</param>
    /// <param name="id">The line's id, when its tickets were issued before it. Otherwise a new one.</param>
    /// <returns>The line, or a validation error.</returns>
    public static Result<OrderLine> Freeze(
        Guid slotId,
        Guid ticketTypeId,
        Guid holdId,
        int quantity,
        decimal unitPrice,
        decimal lineTotal,
        string? currency,
        string? breakdown,
        Guid? id = null)
    {
        if (slotId == Guid.Empty || ticketTypeId == Guid.Empty || holdId == Guid.Empty)
        {
            return Result<OrderLine>.Failure(OrderErrors.Incomplete);
        }

        if (quantity <= 0)
        {
            return Result<OrderLine>.Failure(OrderErrors.Incomplete);
        }

        if (unitPrice < 0m || lineTotal < 0m)
        {
            return Result<OrderLine>.Failure(OrderErrors.TotalNegative);
        }

        // Qualified because this type's own Currency property shadows the type name here.
        if (Common.Currency.FromCode(currency).IsFailure || string.IsNullOrWhiteSpace(breakdown))
        {
            return Result<OrderLine>.Failure(OrderErrors.Incomplete);
        }

        return Result<OrderLine>.Success(new OrderLine(
            id ?? RoutedId.CreateBeside(slotId),
            slotId,
            ticketTypeId,
            holdId,
            quantity,
            unitPrice,
            lineTotal,
            currency!.Trim().ToUpperInvariant(),
            breakdown!));
    }
}
