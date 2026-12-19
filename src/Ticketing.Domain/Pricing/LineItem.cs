using Ticketing.Domain.Common;

namespace Ticketing.Domain.Pricing;

/// <summary>
/// One entry in a priced line's breakdown: what a stage did and what it was worth
/// (docs/design/phase1.md section 7).
/// </summary>
/// <param name="Stage">Which stage added this component.</param>
/// <param name="Label">
/// Human-readable description, shown to the buyer and kept in the frozen breakdown.
/// </param>
/// <param name="Amount">
/// The amount this component contributes, per unit. Negative for a discount, positive for a fee
/// or tax.
/// </param>
/// <remarks>
/// Signed rather than paired with a separate "kind" field, so summing a breakdown is addition and
/// nothing has to remember which entries to subtract. A refund reads these back and must arrive at
/// the same figure years later (invariant 4).
/// </remarks>
public sealed record PriceComponent(PricingStage Stage, string Label, Money Amount);

/// <summary>
/// One priced basket line: a quantity of one ticket type, with the breakdown that produced its
/// price (docs/design/phase1.md section 7).
/// </summary>
/// <remarks>
/// Immutable. A rule does not mutate a line, it returns a new one with a component appended, so
/// the pipeline cannot be made order-dependent by a rule that edits something a later stage
/// already read.
/// </remarks>
public sealed record LineItem
{
    private readonly List<PriceComponent> _components;

    private LineItem(
        Guid ticketTypeId,
        Guid slotId,
        int quantity,
        Currency currency,
        List<PriceComponent> components)
    {
        TicketTypeId = ticketTypeId;
        SlotId = slotId;
        Quantity = quantity;
        Currency = currency;
        _components = components;
    }

    /// <summary>The admission category being priced.</summary>
    public Guid TicketTypeId { get; }

    /// <summary>The slot being priced.</summary>
    public Guid SlotId { get; }

    /// <summary>How many units.</summary>
    public int Quantity { get; }

    /// <summary>The currency every component is in.</summary>
    public Currency Currency { get; }

    /// <summary>What each stage contributed, in the order the stages ran.</summary>
    public IReadOnlyList<PriceComponent> Components => _components;

    /// <summary>The price of one unit: every component summed, rounded at each step.</summary>
    public Money UnitPrice
    {
        get
        {
            var total = 0m;
            foreach (var component in _components)
            {
                total += component.Amount.Amount;
            }

            return Money.Of(Currency.Round(total), Currency);
        }
    }

    /// <summary>The line's total: the rounded unit price times the quantity.</summary>
    /// <remarks>
    /// Rounded per unit and then multiplied, not multiplied and then rounded. The two differ by up
    /// to a cent per unit, and this order is the one a buyer can verify: the price they were shown
    /// per ticket, times the number of tickets.
    /// </remarks>
    public Money Total => Money.Of(Currency.Round(UnitPrice.Amount * Quantity), Currency);

    /// <summary>Starts a line at a ticket type's base price.</summary>
    /// <param name="ticketTypeId">The admission category.</param>
    /// <param name="slotId">The slot.</param>
    /// <param name="quantity">How many units. Must be greater than zero.</param>
    /// <param name="basePrice">The ticket type's base price.</param>
    /// <returns>The line, or a validation error.</returns>
    public static Result<LineItem> Start(
        Guid ticketTypeId,
        Guid slotId,
        int quantity,
        Money basePrice)
    {
        if (ticketTypeId == Guid.Empty || slotId == Guid.Empty)
        {
            return Result<LineItem>.Failure(PricingErrors.LineIncomplete);
        }

        if (quantity <= 0)
        {
            return Result<LineItem>.Failure(PricingErrors.QuantityInvalid);
        }

        if (basePrice.IsNegative)
        {
            return Result<LineItem>.Failure(PricingErrors.BasePriceNegative);
        }

        var rounded = Money.Of(basePrice.Currency.Round(basePrice.Amount), basePrice.Currency);

        return Result<LineItem>.Success(new LineItem(
            ticketTypeId,
            slotId,
            quantity,
            basePrice.Currency,
            [new PriceComponent(PricingStage.BasePrice, "Base price", rounded)]));
    }

    /// <summary>Returns a copy of this line with one more component appended.</summary>
    /// <param name="component">What the stage contributed.</param>
    /// <returns>The new line.</returns>
    /// <remarks>
    /// The amount is rounded to the currency's minor unit here, so "amounts round at every step"
    /// holds however a rule computed its figure. A rule returning 1/3 of a dollar cannot leak
    /// fractions of a cent into the total.
    /// </remarks>
    public LineItem With(PriceComponent component)
    {
        ArgumentNullException.ThrowIfNull(component);

        var rounded = new PriceComponent(
            component.Stage,
            component.Label,
            Money.Of(Currency.Round(component.Amount.Amount), Currency));

        return new LineItem(
            TicketTypeId,
            SlotId,
            Quantity,
            Currency,
            [.. _components, rounded]);
    }

    /// <summary>The running unit price after every stage up to, but not including, a given one.</summary>
    /// <param name="stage">The stage about to run.</param>
    /// <returns>What one unit costs so far.</returns>
    /// <remarks>
    /// What a percentage rule multiplies. A fee of 10% at the Fees stage means 10% of the
    /// discounted price, not of the base price, and a rule that reached for the base price
    /// directly would charge the wrong amount on every discounted basket.
    /// </remarks>
    public Money SubtotalBefore(PricingStage stage)
    {
        var total = 0m;
        foreach (var component in _components)
        {
            if (component.Stage < stage)
            {
                total += component.Amount.Amount;
            }
        }

        return Money.Of(Currency.Round(total), Currency);
    }
}
