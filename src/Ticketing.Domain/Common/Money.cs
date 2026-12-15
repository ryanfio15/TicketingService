namespace Ticketing.Domain.Common;

/// <summary>
/// An amount of money in a specific currency. Always <see cref="decimal"/>, never
/// floating point, and always rounded to the currency's minor unit, so a sum of
/// <see cref="Money"/> values reconciles exactly (docs/design/phase1.md section 7).
/// </summary>
public readonly record struct Money : IComparable<Money>
{
    private Money(decimal amount, Currency currency)
    {
        Amount = amount;
        Currency = currency;
    }

    /// <summary>The amount, rounded to <see cref="Currency"/>'s minor unit.</summary>
    public decimal Amount { get; }

    /// <summary>The currency this amount is denominated in.</summary>
    public Currency Currency { get; }

    /// <summary>True when the amount is exactly zero.</summary>
    public bool IsZero => Amount == 0m;

    /// <summary>True when the amount is below zero.</summary>
    public bool IsNegative => Amount < 0m;

    /// <summary>Creates an amount, rounding to the currency's minor unit.</summary>
    /// <param name="amount">The amount. Rounded away from zero at the midpoint.</param>
    /// <param name="currency">The currency.</param>
    /// <returns>The money value.</returns>
    public static Money Of(decimal amount, Currency currency) =>
        new(currency.Round(amount), currency);

    /// <summary>Zero in the given currency.</summary>
    /// <param name="currency">The currency.</param>
    /// <returns>A zero amount.</returns>
    public static Money Zero(Currency currency) => new(0m, currency);

    /// <summary>
    /// Adds two amounts of the same currency.
    /// </summary>
    /// <param name="other">The amount to add.</param>
    /// <returns>The sum, or <see cref="MoneyErrors.CurrencyMismatch"/> if the currencies differ.</returns>
    public Result<Money> Add(Money other) =>
        Currency == other.Currency
            ? Result<Money>.Success(Of(Amount + other.Amount, Currency))
            : Result<Money>.Failure(MoneyErrors.CurrencyMismatch);

    /// <summary>
    /// Subtracts an amount of the same currency. The result may be negative; refunds and
    /// exchange differences rely on that.
    /// </summary>
    /// <param name="other">The amount to subtract.</param>
    /// <returns>The difference, or <see cref="MoneyErrors.CurrencyMismatch"/> if the currencies differ.</returns>
    public Result<Money> Subtract(Money other) =>
        Currency == other.Currency
            ? Result<Money>.Success(Of(Amount - other.Amount, Currency))
            : Result<Money>.Failure(MoneyErrors.CurrencyMismatch);

    /// <summary>
    /// Multiplies by a whole quantity, as when pricing a line of N tickets.
    /// </summary>
    /// <param name="quantity">The quantity. Must not be negative.</param>
    /// <returns>The product, or <see cref="MoneyErrors.NegativeQuantity"/>.</returns>
    public Result<Money> Multiply(int quantity) =>
        quantity < 0
            ? Result<Money>.Failure(MoneyErrors.NegativeQuantity)
            : Result<Money>.Success(Of(Amount * quantity, Currency));

    /// <summary>
    /// Converts to the provider's minor units, e.g. 25.00 USD becomes 2500 cents.
    /// Payment gateways take integers, and the conversion happens once at that boundary
    /// (docs/design/phase1.md section 9).
    /// </summary>
    /// <returns>The amount in minor units.</returns>
    public long ToMinorUnits()
    {
        var factor = 1m;
        for (var i = 0; i < Currency.MinorUnits; i++)
        {
            factor *= 10m;
        }

        return (long)decimal.Round(Amount * factor, 0, MidpointRounding.AwayFromZero);
    }

    /// <inheritdoc />
    public int CompareTo(Money other) => Currency == other.Currency
        ? Amount.CompareTo(other.Amount)
        : throw new InvalidOperationException(
            $"Cannot compare {Currency.Code} with {other.Currency.Code}.");

    /// <inheritdoc />
    public override string ToString() => $"{Currency.Format(Amount)} {Currency.Code}";

    /// <summary>Less-than operator. Throws when the currencies differ.</summary>
    public static bool operator <(Money left, Money right) => left.CompareTo(right) < 0;

    /// <summary>Less-than-or-equal operator. Throws when the currencies differ.</summary>
    public static bool operator <=(Money left, Money right) => left.CompareTo(right) <= 0;

    /// <summary>Greater-than operator. Throws when the currencies differ.</summary>
    public static bool operator >(Money left, Money right) => left.CompareTo(right) > 0;

    /// <summary>Greater-than-or-equal operator. Throws when the currencies differ.</summary>
    public static bool operator >=(Money left, Money right) => left.CompareTo(right) >= 0;
}

/// <summary>Error codes raised by money arithmetic.</summary>
public static class MoneyErrors
{
    /// <summary>Two amounts in different currencies were combined.</summary>
    public static readonly Error CurrencyMismatch = new(
        "MONEY_CURRENCY_MISMATCH",
        "Cannot combine amounts in different currencies.");

    /// <summary>A money value was multiplied by a negative quantity.</summary>
    public static readonly Error NegativeQuantity = new(
        "MONEY_NEGATIVE_QUANTITY",
        "Quantity must not be negative.");
}
