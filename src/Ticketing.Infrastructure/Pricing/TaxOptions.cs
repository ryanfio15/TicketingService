namespace Ticketing.Infrastructure.Pricing;

/// <summary>Flat tax rates per jurisdiction (ADR 0005).</summary>
public sealed class TaxOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "Tax";

    /// <summary>
    /// Percentage rate per jurisdiction key, e.g. <c>{ "US-NY": 8.875 }</c>.
    /// </summary>
    /// <remarks>
    /// Ordinal keys, because a jurisdiction code is an identifier rather than text: a
    /// culture-aware comparison could make "us-ny" and "US-NY" collide or not depending on the
    /// host's locale.
    /// </remarks>
    public Dictionary<string, decimal> Rates { get; } = new(StringComparer.Ordinal);
}
