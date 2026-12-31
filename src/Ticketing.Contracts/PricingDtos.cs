using Ticketing.Domain.Pricing;

namespace Ticketing.Contracts;

/// <summary>One component of a quoted line's breakdown.</summary>
/// <param name="Stage">Which pricing stage produced it.</param>
/// <param name="Label">What the buyer sees.</param>
/// <param name="Amount">Its per-unit contribution. Negative for a discount.</param>
/// <remarks>
/// Here rather than beside the quote it came from, because an order line carries the breakdown
/// frozen at checkout (invariant 4) and a shopper has to be shown it. Quoting itself stays in the
/// Application layer; this is the one piece of it the HTTP surface exchanges.
/// </remarks>
public sealed record PriceComponentResponse(PricingStage Stage, string Label, MoneyDto Amount);
