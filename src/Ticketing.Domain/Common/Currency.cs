using System.Globalization;

namespace Ticketing.Domain.Common;

/// <summary>
/// An ISO 4217 currency code and the number of decimal places its minor unit uses.
/// Money is always rounded to this precision, so totals reconcile to the cent
/// (docs/design/phase1.md section 7).
/// </summary>
public readonly record struct Currency
{
    // Currencies whose minor unit is not two decimals. Everything else defaults to 2.
    // This is the short list that actually appears in ticketing; extend as markets are added.
    private static readonly Dictionary<string, int> NonStandardMinorUnits = new(StringComparer.Ordinal)
    {
        ["JPY"] = 0,
        ["KRW"] = 0,
        ["VND"] = 0,
        ["CLP"] = 0,
        ["ISK"] = 0,
        ["BHD"] = 3,
        ["IQD"] = 3,
        ["JOD"] = 3,
        ["KWD"] = 3,
        ["OMR"] = 3,
        ["TND"] = 3,
    };

    private Currency(string code)
    {
        Code = code;
        MinorUnits = NonStandardMinorUnits.TryGetValue(code, out var units) ? units : 2;
    }

    /// <summary>The three-letter uppercase ISO 4217 code, e.g. <c>USD</c>.</summary>
    public string Code { get; }

    /// <summary>Decimal places in this currency's minor unit. 2 for USD, 0 for JPY, 3 for KWD.</summary>
    public int MinorUnits { get; }

    /// <summary>United States dollar. Convenience for tests and defaults.</summary>
    public static Currency Usd => new("USD");

    /// <summary>
    /// Parses a three-letter ISO 4217 code. Input is uppercased, so <c>usd</c> is accepted.
    /// </summary>
    /// <param name="code">The currency code.</param>
    /// <returns>The currency, or <see cref="CurrencyErrors.Invalid"/> if the code is malformed.</returns>
    public static Result<Currency> FromCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return Result<Currency>.Failure(CurrencyErrors.Invalid);
        }

        var trimmed = code.Trim();
        if (trimmed.Length != 3 || !trimmed.All(char.IsAsciiLetter))
        {
            return Result<Currency>.Failure(CurrencyErrors.Invalid);
        }

        return Result<Currency>.Success(new Currency(trimmed.ToUpperInvariant()));
    }

    /// <inheritdoc />
    public override string ToString() => Code ?? string.Empty;

    /// <summary>
    /// Rounds an amount to this currency's minor unit, away from zero at the midpoint
    /// (docs/design/phase1.md section 7).
    /// </summary>
    /// <param name="amount">The amount to round.</param>
    /// <returns>The rounded amount.</returns>
    public decimal Round(decimal amount) =>
        Math.Round(amount, MinorUnits, MidpointRounding.AwayFromZero);

    /// <summary>Formats an amount using this currency's precision, invariant culture.</summary>
    /// <param name="amount">The amount to format.</param>
    /// <returns>A plain decimal string such as <c>25.00</c>.</returns>
    public string Format(decimal amount) =>
        Round(amount).ToString("F" + MinorUnits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}

/// <summary>Error codes raised when parsing a currency.</summary>
public static class CurrencyErrors
{
    /// <summary>The code is not three ASCII letters.</summary>
    public static readonly Error Invalid = new(
        "CURRENCY_INVALID",
        "Currency must be a three-letter ISO 4217 code.");
}
