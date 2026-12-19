using Ticketing.Domain.Common;

namespace Ticketing.Domain.Pricing;

/// <summary>A fully priced basket (docs/design/phase1.md section 7).</summary>
/// <param name="Lines">Each basket line with its breakdown.</param>
/// <param name="Currency">The currency of every amount.</param>
/// <param name="Total">The order total.</param>
/// <remarks>
/// <see cref="Total"/> is the sum of the lines' already-rounded totals, so the figure the buyer is
/// charged is exactly the sum of the figures they were shown. Computing it from unrounded
/// intermediates would produce an order total that does not equal its own lines — the kind of
/// penny discrepancy that only surfaces during reconciliation, months later, against a payment
/// provider's figures.
/// </remarks>
public sealed record PriceQuote(IReadOnlyList<LineItem> Lines, Currency Currency, Money Total)
{
    /// <summary>Builds a quote from priced lines, summing their rounded totals.</summary>
    /// <param name="lines">The priced lines.</param>
    /// <param name="currency">The quote's currency.</param>
    /// <returns>The quote.</returns>
    /// <remarks>
    /// The one place the order total is computed, so the engine and the tax stage cannot disagree
    /// about how it is derived. Stage 7 runs outside the engine -- tax may be an external call,
    /// which the engine stays free of -- and still has to arrive at a total the same way.
    /// </remarks>
    public static PriceQuote From(IReadOnlyList<LineItem> lines, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var total = 0m;
        foreach (var line in lines)
        {
            total += line.Total.Amount;
        }

        return new PriceQuote(lines, currency, Money.Of(currency.Round(total), currency));
    }
}

/// <summary>
/// Prices a basket by running every configured rule through the fixed stages
/// (docs/design/phase1.md section 7).
/// </summary>
/// <remarks>
/// <para>
/// Pure and deterministic: no clock, no database, no injected services. The same context always
/// yields the same quote, which is what lets checkout re-price a basket and compare, and lets a
/// refund re-derive a years-old breakdown rather than trusting a stored number.
/// </para>
/// <para>
/// Lives in the domain for the same reason. Pricing is the business, not plumbing, and keeping it
/// free of dependencies is what makes it exhaustively unit-testable — which the spec asks for
/// explicitly.
/// </para>
/// </remarks>
public sealed class PricingEngine : IPricingEngine
{
    /// <summary>The stages, in the order they run.</summary>
    /// <remarks>
    /// Tax is absent on purpose. Stage 7 may be an external call (ADR 0005), and the engine is a
    /// pure synchronous function with no I/O in it, so tax is applied by the caller after these
    /// stages have run. Including it here would either make the whole engine async or smuggle a
    /// network call into something the spec requires to be deterministic and database-free.
    /// </remarks>
    private static readonly PricingStage[] Stages =
    [
        PricingStage.Channel,
        PricingStage.Date,
        PricingStage.QuantityTier,
        PricingStage.PromoCode,
        PricingStage.Fees,
    ];

    /// <inheritdoc />
    public Result<PriceQuote> Calculate(PricingContext context, IReadOnlyList<IPriceRule> rules)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(rules);

        if (context.Entries.Count == 0)
        {
            return Result<PriceQuote>.Failure(PricingErrors.BasketEmpty);
        }

        var lines = new List<LineItem>(context.Entries.Count);

        foreach (var entry in context.Entries)
        {
            if (entry.BasePrice.Currency != context.Currency)
            {
                // Mixing currencies in one basket would make the order total meaningless, and
                // Money refuses to add across currencies anyway. Caught here so the caller gets a
                // business error rather than a failed Result deep inside a rule.
                return Result<PriceQuote>.Failure(PricingErrors.CurrencyMismatch);
            }

            var line = LineItem.Start(
                entry.TicketTypeId,
                entry.SlotId,
                entry.Quantity,
                entry.BasePrice);

            if (line.IsFailure)
            {
                return Result<PriceQuote>.Failure(line.Error);
            }

            var priced = RunStages(context, line.Value, rules);

            if (priced.UnitPrice.IsNegative)
            {
                // Rules can legitimately discount to zero -- a complimentary ticket -- but below
                // zero means paying the buyer to attend, which is always a misconfiguration
                // rather than an intent.
                return Result<PriceQuote>.Failure(PricingErrors.NegativeTotal);
            }

            lines.Add(priced);
        }

        return Result<PriceQuote>.Success(PriceQuote.From(lines, context.Currency));
    }

    private static LineItem RunStages(
        PricingContext context,
        LineItem line,
        IReadOnlyList<IPriceRule> rules)
    {
        foreach (var stage in Stages)
        {
            // Sorted per stage rather than once, because Priority only orders rules against others
            // in the same stage. A global sort would let a stage-6 priority 1 rule run before a
            // stage-2 priority 9 one.
            var stageRules = rules
                .Where(rule => rule.Stage == stage)
                .OrderBy(rule => rule.Priority)
                .ToList();

            foreach (var rule in stageRules)
            {
                if (!rule.AppliesTo(context, line))
                {
                    continue;
                }

                line = rule.Apply(context, line);

                if (!rule.IsStackable)
                {
                    // This rule is the last word in its stage. Two stacking percentage discounts
                    // compound into a figure neither author intended.
                    break;
                }
            }
        }

        return line;
    }
}

/// <summary>Prices a basket.</summary>
/// <remarks>
/// An interface so pricing can be substituted in tests of the things that consume a quote, and so
/// spec section 7's signature is honoured. There is one implementation and no plan for another.
/// </remarks>
public interface IPricingEngine
{
    /// <summary>Prices a basket against a set of rules.</summary>
    /// <param name="context">The basket and its circumstances.</param>
    /// <param name="rules">The rules configured for the product being priced.</param>
    /// <returns>The itemised quote, or a validation error.</returns>
    Result<PriceQuote> Calculate(PricingContext context, IReadOnlyList<IPriceRule> rules);
}
