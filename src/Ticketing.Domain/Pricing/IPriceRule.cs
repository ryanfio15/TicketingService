using Ticketing.Domain.Common;

namespace Ticketing.Domain.Pricing;

/// <summary>
/// One pricing rule (docs/design/phase1.md section 7).
/// </summary>
/// <remarks>
/// Rules run in stage order, and by <see cref="Priority"/> within a stage. A rule marked
/// non-stackable stops later rules in its own stage, which is how "the best single discount"
/// behaviour is expressed without the engine knowing what a discount is.
/// </remarks>
public interface IPriceRule
{
    /// <summary>Which stage this rule belongs to.</summary>
    PricingStage Stage { get; }

    /// <summary>Order within the stage. Lower runs first.</summary>
    int Priority { get; }

    /// <summary>
    /// Whether later rules in the same stage may also apply after this one has.
    /// </summary>
    /// <remarks>
    /// False means this rule is the last word in its stage. Two stacking percentage discounts
    /// compound into a figure neither author intended, so most discounts are non-stackable and
    /// most fees are not.
    /// </remarks>
    bool IsStackable { get; }

    /// <summary>Whether this rule applies to a line in a given context.</summary>
    /// <param name="context">The basket and its circumstances.</param>
    /// <param name="line">The line as it stands after earlier stages.</param>
    /// <returns>True when <see cref="Apply"/> should run.</returns>
    bool AppliesTo(PricingContext context, LineItem line);

    /// <summary>Applies this rule, returning the line with one more component.</summary>
    /// <param name="context">The basket and its circumstances.</param>
    /// <param name="line">The line as it stands after earlier stages.</param>
    /// <returns>The line with this rule's contribution appended.</returns>
    LineItem Apply(PricingContext context, LineItem line);
}

/// <summary>Error codes raised by the pricing module.</summary>
public static class PricingErrors
{
    /// <summary>A basket line was missing its slot or ticket type.</summary>
    public static readonly Error LineIncomplete = new(
        "PRICING_LINE_INCOMPLETE",
        "A priced line must name both a slot and a ticket type.");

    /// <summary>A quantity was zero or negative.</summary>
    public static readonly Error QuantityInvalid = new(
        "PRICING_QUANTITY_INVALID",
        "Quantity must be greater than zero.");

    /// <summary>A ticket type's base price was negative.</summary>
    public static readonly Error BasePriceNegative = new(
        "PRICING_BASE_PRICE_NEGATIVE",
        "A base price must not be negative.");

    /// <summary>The basket was empty.</summary>
    public static readonly Error BasketEmpty = new(
        "PRICING_BASKET_EMPTY",
        "A quote needs at least one basket line.");

    /// <summary>A basket entry's currency did not match the quote's.</summary>
    public static readonly Error CurrencyMismatch = new(
        "PRICING_CURRENCY_MISMATCH",
        "Every line in a basket must be priced in the same currency.");

    /// <summary>Rules reduced a line below zero.</summary>
    public static readonly Error NegativeTotal = new(
        "PRICING_NEGATIVE_TOTAL",
        "Pricing rules reduced a line below zero, which would pay the buyer to attend.");

    /// <summary>A ticket type in the basket has no price set.</summary>
    public static readonly Error TicketTypeUnpriced = new(
        "PRICING_TICKET_TYPE_UNPRICED",
        "That ticket type has no base price, so it cannot be sold.");

    /// <summary>A configured rule's parameters did not make sense.</summary>
    public static readonly Error RuleInvalid = new(
        "PRICING_RULE_INVALID",
        "That pricing rule's configuration is not valid.");

    /// <summary>A redemption was missing a required field.</summary>
    public static readonly Error RedemptionIncomplete = new(
        "PRICING_REDEMPTION_INCOMPLETE",
        "A promo code redemption requires an organization, a rule, an order and a code.");

    /// <summary>The promotional code has no uses left.</summary>
    public static readonly Error PromoCodeExhausted = new(
        "PRICING_PROMO_CODE_EXHAUSTED",
        "That promotional code has no uses left.");

    /// <summary>No rule with that id exists on the product.</summary>
    public static readonly Error RuleNotFound = new(
        "PRICING_RULE_NOT_FOUND",
        "No pricing rule with that id exists on this product.");
}
