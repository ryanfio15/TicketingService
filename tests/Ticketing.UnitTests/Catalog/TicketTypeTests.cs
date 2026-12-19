using Shouldly;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;

namespace Ticketing.UnitTests.Catalog;

/// <summary>
/// Ticket type rules. The price and quantity rules are what the publish gate and, later, the
/// pricing engine depend on, so they are test-first territory.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TicketTypeTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid ProductId = Guid.CreateVersion7();
    private static readonly Money Adult = Money.Of(25.00m, Currency.Usd);

    [Fact]
    public void Create_WithValidInput_StartsActive()
    {
        var result = CreateTicketType();

        result.IsSuccess.ShouldBeTrue();
        result.Value.IsActive.ShouldBeTrue();
        result.Value.BasePrice.ShouldBe(Adult);
    }

    [Fact]
    public void Create_WithoutAPrice_IsAllowedAndLeavesItUnset()
    {
        // Admins create the categories first and price them afterwards. An unpriced ticket type
        // must be representable, otherwise the publish rule that rejects one is unreachable.
        // Calls Create directly: the helper's default price is what every other test wants.
        var result = TicketType.Create(Org, ProductId, "ADULT", "Adult", null, 1, 10);

        result.IsSuccess.ShouldBeTrue();
        result.Value.BasePrice.ShouldBeNull();
        result.Value.BasePriceAmount.ShouldBeNull();
        result.Value.BasePriceCurrency.ShouldBeNull();
    }

    [Fact]
    public void Create_WithZeroPrice_IsAllowed()
    {
        // Free admission is a real ticket type, and it is distinct from "not priced yet".
        var result = CreateTicketType(price: Money.Zero(Currency.Usd));

        result.IsSuccess.ShouldBeTrue();
        result.Value.BasePrice.ShouldNotBeNull();
        result.Value.BasePrice!.Value.IsZero.ShouldBeTrue();
    }

    [Fact]
    public void Create_WithNegativePrice_ReturnsPriceNegative()
    {
        var result = CreateTicketType(price: Money.Of(-1.00m, Currency.Usd));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(TicketTypeErrors.PriceNegative);
    }

    [Fact]
    public void Create_WithLowercaseCode_UppercasesIt()
    {
        // Codes are matched by partners; ADULT and adult must not both exist and look distinct.
        var result = CreateTicketType(code: "adult");

        result.IsSuccess.ShouldBeTrue();
        result.Value.Code.ShouldBe("ADULT");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space")]
    [InlineData("punctuation!")]
    [InlineData("WAY_TOO_LONG_A_CODE_FOR_A_TICKET_TYPE_HERE")]
    public void Create_WithUnusableCode_ReturnsCodeInvalid(string? code)
    {
        var result = CreateTicketType(code: code);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(TicketTypeErrors.CodeInvalid);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-1, 10)]
    [InlineData(5, 4)]
    [InlineData(1, 101)]
    public void Create_WithUnusableQuantityRange_ReturnsQuantityRangeInvalid(int min, int max)
    {
        var result = CreateTicketType(minPerOrder: min, maxPerOrder: max);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(TicketTypeErrors.QuantityRangeInvalid);
    }

    [Fact]
    public void Create_AtTheQuantityCeiling_IsAllowed()
    {
        var result = CreateTicketType(minPerOrder: 1, maxPerOrder: TicketType.MaxQuantityCeiling);

        result.IsSuccess.ShouldBeTrue();
        result.Value.MaxPerOrder.ShouldBe(TicketType.MaxQuantityCeiling);
    }

    [Fact]
    public void Update_WithNullPrice_ClearsIt()
    {
        // Unpricing is how an operator takes a category back to unfinished rather than
        // accidentally selling it for nothing.
        var ticketType = CreateTicketType().Value;

        ticketType.Update("Adult", null, 1, 10).IsSuccess.ShouldBeTrue();

        ticketType.BasePrice.ShouldBeNull();
    }

    [Fact]
    public void Update_DoesNotChangeTheCode()
    {
        var ticketType = CreateTicketType().Value;

        ticketType.Update("Renamed", Adult, 1, 10).IsSuccess.ShouldBeTrue();

        ticketType.Name.ShouldBe("Renamed");
        ticketType.Code.ShouldBe("ADULT");
    }

    [Fact]
    public void Update_WithUnusableQuantityRange_LeavesTheTicketTypeUnchanged()
    {
        var ticketType = CreateTicketType().Value;

        var result = ticketType.Update("Renamed", Adult, 10, 2);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(TicketTypeErrors.QuantityRangeInvalid);
        ticketType.Name.ShouldBe("Adult");
    }

    [Fact]
    public void Deactivate_ThenActivate_RoundTrips()
    {
        var ticketType = CreateTicketType().Value;

        ticketType.Deactivate();
        ticketType.IsActive.ShouldBeFalse();

        ticketType.Activate();
        ticketType.IsActive.ShouldBeTrue();
    }

    [Fact]
    public void Deactivate_IsIdempotent()
    {
        var ticketType = CreateTicketType().Value;

        ticketType.Deactivate().IsSuccess.ShouldBeTrue();
        ticketType.Deactivate().IsSuccess.ShouldBeTrue();
        ticketType.IsActive.ShouldBeFalse();
    }

    [Fact]
    public void BasePrice_RoundTripsThroughTheStoredColumns()
    {
        // The price is persisted as an amount and a currency code rather than a complex type,
        // so the recomposed Money must equal what went in, including its currency.
        var ticketType = CreateTicketType(price: Money.Of(12.345m, Currency.Usd)).Value;

        ticketType.BasePriceCurrency.ShouldBe("USD");

        // Money.Of rounds to the currency's minor unit on the way in.
        ticketType.BasePriceAmount.ShouldBe(12.35m);
        ticketType.BasePrice.ShouldBe(Money.Of(12.35m, Currency.Usd));
    }

    private static Result<TicketType> CreateTicketType(
        string? code = "ADULT",
        Money? price = null,
        int minPerOrder = 1,
        int maxPerOrder = 10) =>
        TicketType.Create(
            Org,
            ProductId,
            code,
            "Adult",
            price ?? Adult,
            minPerOrder,
            maxPerOrder);
}
