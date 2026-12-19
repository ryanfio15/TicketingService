using Ticketing.Domain.Common;

namespace Ticketing.Domain.Pricing;

/// <summary>One basket entry to be priced.</summary>
/// <param name="SlotId">The slot.</param>
/// <param name="TicketTypeId">The admission category.</param>
/// <param name="Quantity">How many units.</param>
/// <param name="BasePrice">The ticket type's base price, which stage 1 starts from.</param>
/// <param name="SlotStartsAt">
/// When the slot runs, in UTC. Date rules compare against this rather than against the moment of
/// purchase: "early bird" means early relative to the event, not to the clock.
/// </param>
public sealed record BasketEntry(
    Guid SlotId,
    Guid TicketTypeId,
    int Quantity,
    Money BasePrice,
    DateTimeOffset SlotStartsAt);

/// <summary>
/// Everything the pricing engine is allowed to know (docs/design/phase1.md section 7).
/// </summary>
/// <param name="Entries">The basket.</param>
/// <param name="Currency">The currency the quote is in.</param>
/// <param name="AsOf">
/// The moment the quote is made. Rules with validity windows compare against this, never against
/// the system clock.
/// </param>
/// <param name="ChannelId">The selling channel, or null for a direct sale.</param>
/// <param name="PromoCode">The promotional code the buyer supplied, if any.</param>
/// <param name="CustomerReference">
/// An opaque buyer reference, for per-customer promo limits. Null when the buyer is anonymous.
/// </param>
/// <remarks>
/// <para>
/// This is the whole input. Pricing is a pure function of it (spec section 7: "given a basket,
/// channel, date and promo code, it always returns the same itemized price and touches no
/// database"), which is what makes a quote reproducible: the same context years later yields the
/// same total, so a refund against a frozen breakdown can be checked rather than trusted.
/// </para>
/// <para>
/// Note what is absent. There is no clock, no repository and no service. A rule that needed one
/// would be a rule whose output could change between the quote and the checkout that re-prices
/// it, which is exactly the drift <c>409 PRICE_CHANGED</c> exists to catch rather than to hide.
/// </para>
/// </remarks>
public sealed record PricingContext(
    IReadOnlyList<BasketEntry> Entries,
    Currency Currency,
    DateTimeOffset AsOf,
    Guid? ChannelId = null,
    string? PromoCode = null,
    string? CustomerReference = null)
{
    /// <summary>Total units across every entry, for quantity-tier rules.</summary>
    /// <remarks>
    /// Counted across the whole basket, not per line: "10% off at 5 or more tickets" is a
    /// statement about the order, and a buyer taking three adult and two child tickets has bought
    /// five.
    /// </remarks>
    public int TotalQuantity
    {
        get
        {
            var total = 0;
            foreach (var entry in Entries)
            {
                total += entry.Quantity;
            }

            return total;
        }
    }
}
