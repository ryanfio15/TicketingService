using Shouldly;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Common;

namespace Ticketing.UnitTests.Common;

/// <summary>
/// The money wire format. This is an API contract clients depend on, and a parsing slip here
/// would charge buyers the wrong amount, so it is covered directly.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MoneyDtoTests
{
    [Fact]
    public void From_RendersTheAmountAtTheCurrencysPrecision()
    {
        // 25 must go out as "25.00", not "25": clients display the string as received.
        var dto = MoneyDto.From(Money.Of(25m, Currency.Usd));

        dto.Amount.ShouldBe("25.00");
        dto.Currency.ShouldBe("USD");
    }

    [Fact]
    public void From_WithAZeroDecimalCurrency_RendersNoDecimalPlaces()
    {
        var yen = Currency.FromCode("JPY").Value;

        MoneyDto.From(Money.Of(1200m, yen)).Amount.ShouldBe("1200");
    }

    [Fact]
    public void From_WithNull_ReturnsNull()
    {
        MoneyDto.From((Money?)null).ShouldBeNull();
    }

    [Fact]
    public void ToMoney_RoundTripsWhatFromProduced()
    {
        var original = Money.Of(25.10m, Currency.Usd);

        var round = MoneyDto.From(original).ToMoney();

        round.IsSuccess.ShouldBeTrue();
        round.Value.ShouldBe(original);
    }

    [Theory]
    [InlineData("1,50")]
    [InlineData("25.00 USD")]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1e5")]
    [InlineData("$25.00")]
    public void ToMoney_WithAMalformedAmount_ReturnsAmountInvalid(string amount)
    {
        // A comma decimal separator is the dangerous one: under a comma locale "1,50" would
        // otherwise parse as 150, charging a buyer a hundredfold.
        var result = new MoneyDto(amount, "USD").ToMoney();

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(MoneyFormatErrors.AmountInvalid);
    }

    [Theory]
    [InlineData("US")]
    [InlineData("USDD")]
    [InlineData("")]
    [InlineData("12A")]
    public void ToMoney_WithAMalformedCurrency_ReturnsCurrencyInvalid(string currency)
    {
        var result = new MoneyDto("25.00", currency).ToMoney();

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(CurrencyErrors.Invalid);
    }

    [Fact]
    public void ToMoney_RoundsToTheCurrencysMinorUnit()
    {
        // A client sending more precision than the currency has gets it rounded once, here at
        // the boundary, rather than carrying a third decimal into pricing.
        var result = new MoneyDto("25.005", "USD").ToMoney();

        result.IsSuccess.ShouldBeTrue();
        result.Value.Amount.ShouldBe(25.01m);
    }

    [Fact]
    public void ToMoney_AcceptsANegativeAmount()
    {
        // Parsing stays neutral: refunds and exchange differences are negative, and whether a
        // negative amount is allowed is each caller's rule, not the wire format's.
        var result = new MoneyDto("-5.00", "USD").ToMoney();

        result.IsSuccess.ShouldBeTrue();
        result.Value.IsNegative.ShouldBeTrue();
    }
}
