using Ticketing.Domain.Common;

namespace Ticketing.UnitTests.Common;

[Trait("Category", "Unit")]
public sealed class CurrencyTests
{
    [Theory]
    [InlineData("USD", 2)]
    [InlineData("EUR", 2)]
    [InlineData("JPY", 0)]
    [InlineData("KRW", 0)]
    [InlineData("KWD", 3)]
    [InlineData("BHD", 3)]
    public void FromCode_KnownCurrency_HasCorrectMinorUnits(string code, int expectedMinorUnits)
    {
        var result = Currency.FromCode(code);

        result.IsSuccess.ShouldBeTrue();
        result.Value.MinorUnits.ShouldBe(expectedMinorUnits);
    }

    [Fact]
    public void FromCode_LowercaseCode_IsNormalisedToUppercase()
    {
        Currency.FromCode("usd").Value.Code.ShouldBe("USD");
    }

    [Fact]
    public void FromCode_SurroundingWhitespace_IsTrimmed()
    {
        Currency.FromCode("  eur ").Value.Code.ShouldBe("EUR");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("US")]
    [InlineData("USDD")]
    [InlineData("US1")]
    public void FromCode_Malformed_Fails(string? code)
    {
        var result = Currency.FromCode(code);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(CurrencyErrors.Invalid);
    }

    [Fact]
    public void FromCode_UnknownButWellFormedCode_DefaultsToTwoMinorUnits()
    {
        // An unrecognised three-letter code is accepted rather than rejected: the list only
        // records exceptions, and refusing new ISO codes would be worse than assuming 2.
        Currency.FromCode("XYZ").Value.MinorUnits.ShouldBe(2);
    }

    [Fact]
    public void Format_UsesCurrencyPrecisionAndInvariantCulture()
    {
        Currency.Usd.Format(5m).ShouldBe("5.00");
        Currency.FromCode("JPY").Value.Format(5m).ShouldBe("5");
        Currency.FromCode("KWD").Value.Format(5m).ShouldBe("5.000");
    }
}
