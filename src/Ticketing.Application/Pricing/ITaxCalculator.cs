using Ticketing.Domain.Pricing;

namespace Ticketing.Application.Pricing;

/// <summary>Where a tax figure came from.</summary>
/// <remarks>
/// Recorded on every quote and, from M4, frozen onto the order. ADR 0005 requires it: whichever
/// outage policy is chosen, an order priced from a fallback has to be findable afterwards, and a
/// reconciler cannot tell one from the other without this.
/// </remarks>
public enum TaxSource
{
    /// <summary>Flat rates from configuration.</summary>
    ConfiguredRate = 1,

    /// <summary>An external tax service.</summary>
    TaxService = 2,

    /// <summary>Configured rates used because the tax service was unreachable.</summary>
    ConfiguredRateFallback = 3,
}

/// <summary>Tax for one line.</summary>
/// <param name="Label">What the buyer sees, e.g. "Sales tax (8.875%)".</param>
/// <param name="Amount">Tax per unit, in the quote's currency.</param>
/// <param name="Source">Where the figure came from.</param>
public sealed record TaxLine(string Label, decimal Amount, TaxSource Source);

/// <summary>
/// Stage 7 of the pricing pipeline (docs/design/phase1.md section 7, ADR 0005).
/// </summary>
/// <remarks>
/// <para>
/// A port rather than a vendor SDK call, so the pricing engine stays a pure function with no
/// network in it. The engine's rounding and reconciliation rules depend on that: stage 7's output
/// feeds the order total, which must equal the sum of its own rounded lines.
/// </para>
/// <para>
/// ADR 0005 records that the maintainer chose a tax-service integration over flat rates, which is
/// why this exists as a port now even though the only adapter is the configured-rate one. Which
/// provider, and what checkout does when the service is unreachable, are still open; the decision
/// that is settled is that stage 7 calls across this boundary.
/// </para>
/// </remarks>
public interface ITaxCalculator
{
    /// <summary>Calculates tax for a line.</summary>
    /// <param name="context">The basket and its circumstances.</param>
    /// <param name="line">The line, priced through stage 6.</param>
    /// <param name="jurisdiction">The venue's tax jurisdiction, or null when it has none set.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tax to add, or null when none applies.</returns>
    Task<TaxLine?> CalculateAsync(
        PricingContext context,
        LineItem line,
        string? jurisdiction,
        CancellationToken cancellationToken);
}
