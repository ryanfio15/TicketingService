using Ticketing.Domain.Common;

namespace Ticketing.UnitTests.Common;

[Trait("Category", "Unit")]
public sealed class MoneyTests
{
    private static Currency Usd => Currency.Usd;

    private static Currency Jpy => Currency.FromCode("JPY").Value;

    private static Currency Kwd => Currency.FromCode("KWD").Value;

    [Fact]
    public void Of_AmountWithExcessPrecision_RoundsToMinorUnit()
    {
        Money.Of(25.004m, Usd).Amount.ShouldBe(25.00m);
        Money.Of(25.006m, Usd).Amount.ShouldBe(25.01m);
    }

    [Fact]
    public void Of_MidpointAmount_RoundsAwayFromZero()
    {
        // Banker's rounding would give 25.00 here. The spec requires AwayFromZero so that
        // totals reconcile with what the pricing engine showed the buyer.
        Money.Of(25.005m, Usd).Amount.ShouldBe(25.01m);
        Money.Of(-25.005m, Usd).Amount.ShouldBe(-25.01m);
    }

    [Fact]
    public void Of_ZeroDecimalCurrency_RoundsToWholeUnits()
    {
        Money.Of(1234.56m, Jpy).Amount.ShouldBe(1235m);
    }

    [Fact]
    public void Of_ThreeDecimalCurrency_KeepsThreePlaces()
    {
        Money.Of(12.3456m, Kwd).Amount.ShouldBe(12.346m);
    }

    [Fact]
    public void Add_SameCurrency_Sums()
    {
        var result = Money.Of(10.50m, Usd).Add(Money.Of(4.25m, Usd));

        result.IsSuccess.ShouldBeTrue();
        result.Value.Amount.ShouldBe(14.75m);
    }

    [Fact]
    public void Add_DifferentCurrency_FailsWithMismatch()
    {
        var result = Money.Of(10m, Usd).Add(Money.Of(10m, Jpy));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(MoneyErrors.CurrencyMismatch);
    }

    [Fact]
    public void Subtract_LargerAmount_AllowsNegativeResult()
    {
        // Exchanges and refunds legitimately produce negative differences.
        var result = Money.Of(10m, Usd).Subtract(Money.Of(15m, Usd));

        result.IsSuccess.ShouldBeTrue();
        result.Value.Amount.ShouldBe(-5m);
        result.Value.IsNegative.ShouldBeTrue();
    }

    [Fact]
    public void Multiply_ByQuantity_ScalesAmount()
    {
        var result = Money.Of(12.34m, Usd).Multiply(4);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Amount.ShouldBe(49.36m);
    }

    [Fact]
    public void Multiply_ByZero_ReturnsZero()
    {
        Money.Of(12.34m, Usd).Multiply(0).Value.IsZero.ShouldBeTrue();
    }

    [Fact]
    public void Multiply_ByNegativeQuantity_Fails()
    {
        var result = Money.Of(12.34m, Usd).Multiply(-1);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(MoneyErrors.NegativeQuantity);
    }

    [Fact]
    public void SumOfRoundedLines_ReconcilesExactly()
    {
        // The property the spec depends on: rounding at every step means the order total is
        // the sum of the line totals, with no stray cent.
        var line = Money.Of(0.335m, Usd);  // rounds to 0.34
        var total = Money.Zero(Usd);

        for (var i = 0; i < 3; i++)
        {
            total = total.Add(line).Value;
        }

        total.Amount.ShouldBe(1.02m);
        line.Multiply(3).Value.Amount.ShouldBe(1.02m);
    }

    [Theory]
    [InlineData(25.00, "USD", 2500L)]
    [InlineData(0.01, "USD", 1L)]
    [InlineData(1234, "JPY", 1234L)]
    [InlineData(12.346, "KWD", 12346L)]
    public void ToMinorUnits_ConvertsForPaymentProvider(decimal amount, string code, long expected)
    {
        var currency = Currency.FromCode(code).Value;

        Money.Of(amount, currency).ToMinorUnits().ShouldBe(expected);
    }

    [Fact]
    public void CompareTo_DifferentCurrencies_Throws()
    {
        var usd = Money.Of(10m, Usd);
        var jpy = Money.Of(10m, Jpy);

        Should.Throw<InvalidOperationException>(() => usd < jpy);
    }

    [Fact]
    public void Equality_SameAmountAndCurrency_AreEqual()
    {
        Money.Of(10m, Usd).ShouldBe(Money.Of(10.000m, Usd));
    }

    [Fact]
    public void Equality_SameAmountDifferentCurrency_AreNotEqual()
    {
        Money.Of(10m, Usd).ShouldNotBe(Money.Of(10m, Jpy));
    }

    [Fact]
    public void ToString_FormatsWithCurrencyPrecision()
    {
        Money.Of(25m, Usd).ToString().ShouldBe("25.00 USD");
        Money.Of(1234m, Jpy).ToString().ShouldBe("1234 JPY");
    }
}
