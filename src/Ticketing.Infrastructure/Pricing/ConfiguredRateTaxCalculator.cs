using System.Globalization;
using Microsoft.Extensions.Options;
using Ticketing.Application.Pricing;
using Ticketing.Domain.Pricing;

namespace Ticketing.Infrastructure.Pricing;

/// <summary>
/// Flat per-jurisdiction tax rates from configuration (ADR 0005).
/// </summary>
/// <param name="options">The configured rates.</param>
/// <remarks>
/// <para>
/// Not a stub. ADR 0005 keeps this adapter permanently: it is what the unit tests price against,
/// what a deployment without tax-service credentials runs on, and the fallback if the chosen
/// outage policy allows one. The tax-service adapter will sit alongside it, not replace it.
/// </para>
/// <para>
/// A jurisdiction with no configured rate yields no tax rather than a failure. Tax-free is a real
/// configuration, and refusing to quote because a rate is absent would make an unconfigured venue
/// unsellable rather than visibly untaxed.
/// </para>
/// </remarks>
internal sealed class ConfiguredRateTaxCalculator(IOptions<TaxOptions> options) : ITaxCalculator
{
    /// <inheritdoc />
    public Task<TaxLine?> CalculateAsync(
        PricingContext context,
        LineItem line,
        string? jurisdiction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(line);

        if (string.IsNullOrWhiteSpace(jurisdiction)
            || !options.Value.Rates.TryGetValue(jurisdiction, out var percentage)
            || percentage == 0m)
        {
            return Task.FromResult<TaxLine?>(null);
        }

        // Tax applies to everything above it in the pipeline -- the discounted, fee-inclusive
        // price -- which is why stage 7 runs last.
        var taxable = line.SubtotalBefore(PricingStage.Tax);
        var amount = context.Currency.Round(taxable.Amount * percentage / 100m);

        var label = string.Create(
            CultureInfo.InvariantCulture,
            $"Tax ({jurisdiction} {percentage.ToString("0.###", CultureInfo.InvariantCulture)}%)");

        return Task.FromResult<TaxLine?>(new TaxLine(label, amount, TaxSource.ConfiguredRate));
    }
}
