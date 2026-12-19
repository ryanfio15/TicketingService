namespace Ticketing.Domain.Pricing;

/// <summary>
/// The fixed stages every basket passes through, in order
/// (docs/design/phase1.md section 7).
/// </summary>
/// <remarks>
/// <para>
/// The order is the design. Discounts apply to the base price, fees apply after discounts, and
/// tax applies last so it is computed on what the buyer actually pays. Shuffling two stages
/// changes what is charged, which is why the sequence is an enum rather than a configurable list:
/// a deployment that could reorder stages could quietly produce a different total for the same
/// basket.
/// </para>
/// <para>
/// Numbered explicitly because the values are persisted on <c>PriceRule</c> rows and appear in
/// the frozen breakdown on <c>OrderLine</c>. Renumbering them would silently reinterpret every
/// historical order.
/// </para>
/// </remarks>
public enum PricingStage
{
    /// <summary>The ticket type's base price. Every line starts here.</summary>
    BasePrice = 1,

    /// <summary>A channel or partner's price override or net rate.</summary>
    Channel = 2,

    /// <summary>Early bird, peak and off-peak, day-of-week or time-of-day.</summary>
    Date = 3,

    /// <summary>Volume discounts, e.g. 10% off at five or more.</summary>
    QuantityTier = 4,

    /// <summary>A promotional code's discount.</summary>
    PromoCode = 5,

    /// <summary>Per-ticket and per-order service fees.</summary>
    Fees = 6,

    /// <summary>Tax, computed on everything above it.</summary>
    Tax = 7,
}
