using System.Globalization;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Common;

/// <summary>
/// Money on the wire: <c>{ "amount": "25.00", "currency": "USD" }</c>.
/// </summary>
/// <param name="Amount">
/// The amount as a decimal string, e.g. <c>25.00</c>. A string, not a JSON number, because
/// JSON numbers are IEEE 754 doubles in most clients and 25.10 does not survive that round trip
/// exactly (CLAUDE.md API conventions).
/// </param>
/// <param name="Currency">The three-letter ISO 4217 code, e.g. <c>USD</c>.</param>
public sealed record MoneyDto(string Amount, string Currency)
{
    /// <summary>Renders a domain money value for the wire.</summary>
    /// <param name="money">The amount to render.</param>
    /// <returns>The wire representation, with the amount at the currency's precision.</returns>
    public static MoneyDto From(Money money) =>
        new(money.Currency.Format(money.Amount), money.Currency.Code);

    /// <summary>Renders a domain money value, or null when there is none.</summary>
    /// <param name="money">The amount to render, or null.</param>
    /// <returns>The wire representation, or null.</returns>
    public static MoneyDto? From(Money? money) => money is { } value ? From(value) : null;

    /// <summary>Parses this wire value into a domain money value.</summary>
    /// <returns>
    /// The money value, <see cref="MoneyFormatErrors.AmountInvalid"/> when the amount is not a
    /// plain decimal, or <see cref="CurrencyErrors.Invalid"/> when the code is malformed.
    /// </returns>
    /// <remarks>
    /// Invariant culture only: a client sending <c>1,50</c> gets an error rather than having it
    /// read as one hundred and fifty under a server locale that uses comma decimals.
    /// </remarks>
    public Result<Money> ToMoney()
    {
        // Qualified because this record's own Currency property shadows the type name here.
        var currency = Domain.Common.Currency.FromCode(Currency);
        if (currency.IsFailure)
        {
            return Result<Money>.Failure(currency.Error);
        }

        if (!decimal.TryParse(
                Amount,
                NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var amount))
        {
            return Result<Money>.Failure(MoneyFormatErrors.AmountInvalid);
        }

        return Result<Money>.Success(Money.Of(amount, currency.Value));
    }
}

/// <summary>Error codes raised when reading money off the wire.</summary>
public static class MoneyFormatErrors
{
    /// <summary>The amount was not a plain invariant-culture decimal string.</summary>
    public static readonly Error AmountInvalid = new(
        "MONEY_AMOUNT_INVALID",
        "Amount must be a decimal string such as \"25.00\", using a period as the decimal separator.");
}
