using Shouldly;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;

namespace Ticketing.UnitTests.Inventory;

/// <summary>Hold creation rules and the convertibility check checkout relies on.</summary>
[Trait("Category", "Unit")]
public sealed class HoldTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid PoolId = Guid.CreateVersion7();
    private static readonly Guid SlotId = Guid.CreateVersion7();
    private static readonly Guid TicketTypeId = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Place_WithValidInput_StartsActive()
    {
        var result = Place();

        result.IsSuccess.ShouldBeTrue();
        result.Value.Status.ShouldBe(HoldStatus.Active);
        result.Value.Quantity.ShouldBe(2);
        result.Value.ExpiresAt.ShouldBe(Now.AddMinutes(10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Place_WithANonPositiveQuantity_ReturnsQuantityInvalid(int quantity)
    {
        var result = Place(quantity: quantity);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(InventoryErrors.QuantityInvalid);
    }

    [Fact]
    public void Place_ExpiringBeforeItIsCreated_ReturnsExpiryInvalid()
    {
        // A hold that has already lapsed protects nothing: the sweep would take its units back
        // before the buyer ever saw it, and the pool would show units held that no live hold
        // justifies.
        var result = Place(expiresAt: Now.AddMinutes(-1));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(InventoryErrors.ExpiryInvalid);
    }

    [Fact]
    public void Place_ExpiringExactlyWhenCreated_ReturnsExpiryInvalid()
    {
        var result = Place(expiresAt: Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(InventoryErrors.ExpiryInvalid);
    }

    [Fact]
    public void Place_WithoutATicketType_ReturnsTicketTypeRequired()
    {
        var result = Hold.Place(Org, PoolId, SlotId, Guid.Empty, 1, Now, Now.AddMinutes(10));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(InventoryErrors.TicketTypeRequired);
    }

    [Fact]
    public void Place_StoresTimesInUtc()
    {
        var local = new DateTimeOffset(2027, 3, 1, 12, 0, 0, TimeSpan.FromHours(-5));

        var result = Hold.Place(Org, PoolId, SlotId, TicketTypeId, 1, local, local.AddMinutes(10));

        result.Value.CreatedAt.Offset.ShouldBe(TimeSpan.Zero);
        result.Value.ExpiresAt.Offset.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void CanConvert_WhileActiveAndUnexpired_IsTrue()
    {
        var hold = Place().Value;

        hold.CanConvert(Now.AddMinutes(9)).ShouldBeTrue();
    }

    [Fact]
    public void CanConvert_AtTheExpiryInstant_IsFalse()
    {
        // Half-open, matching the sales window elsewhere: the hold protects [created, expires).
        var hold = Place().Value;

        hold.CanConvert(Now.AddMinutes(10)).ShouldBeFalse();
    }

    [Fact]
    public void CanConvert_AfterExpiry_IsFalseEvenThoughTheRowIsStillActive()
    {
        // The sweep runs every 15 seconds, so a hold that lapsed moments ago is still Active in
        // the table. Checkout must not convert it just because the status says so.
        var hold = Place().Value;

        hold.Status.ShouldBe(HoldStatus.Active);
        hold.CanConvert(Now.AddMinutes(11)).ShouldBeFalse();
    }

    private static Result<Hold> Place(int quantity = 2, DateTimeOffset? expiresAt = null) =>
        Hold.Place(
            Org,
            PoolId,
            SlotId,
            TicketTypeId,
            quantity,
            Now,
            expiresAt ?? Now.AddMinutes(Hold.DefaultHoldMinutes));
}
