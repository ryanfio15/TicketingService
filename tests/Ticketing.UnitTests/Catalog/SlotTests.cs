using Shouldly;
using Ticketing.Domain.Catalog;

namespace Ticketing.UnitTests.Catalog;

/// <summary>
/// Slot rules. The sales window decides when inventory may be drawn down, so it is covered
/// directly rather than through the endpoints.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SlotTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid ProductId = Guid.CreateVersion7();
    private static readonly DateTimeOffset Start = new(2027, 3, 1, 19, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Create_WithValidTimes_StartsScheduled()
    {
        var result = CreateSlot();

        result.IsSuccess.ShouldBeTrue();
        result.Value.Status.ShouldBe(SlotStatus.Scheduled);
    }

    [Fact]
    public void Create_NormalisesTimesToUtc()
    {
        // Everything stored is UTC however the caller expressed it (CLAUDE.md).
        var eastern = new DateTimeOffset(2027, 3, 1, 14, 30, 0, TimeSpan.FromHours(-5));

        var result = Slot.Create(Org, ProductId, eastern, eastern.AddHours(2), null, eastern);

        result.IsSuccess.ShouldBeTrue();
        result.Value.StartsAt.Offset.ShouldBe(TimeSpan.Zero);
        result.Value.StartsAt.ShouldBe(new DateTimeOffset(2027, 3, 1, 19, 30, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Create_WithEndBeforeStart_ReturnsTimesInvalid()
    {
        var result = Slot.Create(Org, ProductId, Start, Start.AddHours(-1), null, Start);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.TimesInvalid);
    }

    [Fact]
    public void Create_WithZeroLength_ReturnsTimesInvalid()
    {
        var result = Slot.Create(Org, ProductId, Start, Start, null, Start);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.TimesInvalid);
    }

    [Fact]
    public void Create_WithSalesOpeningAfterItCloses_ReturnsSalesWindowInvalid()
    {
        var result = Slot.Create(
            Org,
            ProductId,
            Start,
            Start.AddHours(2),
            salesOpenAt: Start.AddMinutes(-10),
            salesCloseAt: Start.AddMinutes(-30));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.SalesWindowInvalid);
    }

    [Fact]
    public void Create_WithSalesClosingAfterTheSlotEnds_ReturnsSalesWindowInvalid()
    {
        // Nothing sold then could be fulfilled.
        var result = Slot.Create(
            Org,
            ProductId,
            Start,
            Start.AddHours(2),
            salesOpenAt: null,
            salesCloseAt: Start.AddHours(3));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.SalesWindowInvalid);
    }

    [Fact]
    public void IsOnSale_BeforeSalesOpen_IsFalse()
    {
        var slot = CreateSlot(salesOpenAt: Start.AddDays(-7), salesCloseAt: Start).Value;

        slot.IsOnSale(Start.AddDays(-8)).ShouldBeFalse();
    }

    [Fact]
    public void IsOnSale_InsideTheWindow_IsTrue()
    {
        var slot = CreateSlot(salesOpenAt: Start.AddDays(-7), salesCloseAt: Start).Value;

        slot.IsOnSale(Start.AddDays(-1)).ShouldBeTrue();
    }

    [Fact]
    public void IsOnSale_AtTheCloseInstant_IsFalse()
    {
        // The window is half open: closing at 19:30 means the last sale is before 19:30.
        var slot = CreateSlot(salesOpenAt: Start.AddDays(-7), salesCloseAt: Start).Value;

        slot.IsOnSale(Start).ShouldBeFalse();
    }

    [Fact]
    public void IsOnSale_AtTheOpenInstant_IsTrue()
    {
        var slot = CreateSlot(salesOpenAt: Start.AddDays(-7), salesCloseAt: Start).Value;

        slot.IsOnSale(Start.AddDays(-7)).ShouldBeTrue();
    }

    [Fact]
    public void IsOnSale_WithNoOpenTime_IsTrueFromTheOutset()
    {
        var slot = CreateSlot(salesOpenAt: null, salesCloseAt: Start).Value;

        slot.IsOnSale(Start.AddYears(-1)).ShouldBeTrue();
    }

    [Fact]
    public void IsOnSale_WhenCancelled_IsFalseInsideTheWindow()
    {
        var slot = CreateSlot(salesOpenAt: Start.AddDays(-7), salesCloseAt: Start).Value;
        slot.Cancel();

        slot.IsOnSale(Start.AddDays(-1)).ShouldBeFalse();
    }

    [Fact]
    public void Reschedule_MovesTheOccurrenceAndItsWindow()
    {
        var slot = CreateSlot().Value;
        var moved = Start.AddDays(1);

        var result = slot.Reschedule(moved, moved.AddHours(2), moved.AddDays(-7), moved);

        result.IsSuccess.ShouldBeTrue();
        slot.StartsAt.ShouldBe(moved);
        slot.SalesCloseAt.ShouldBe(moved);
    }

    [Fact]
    public void Reschedule_WithInvalidTimes_LeavesTheSlotUnchanged()
    {
        var slot = CreateSlot().Value;

        var result = slot.Reschedule(Start, Start.AddHours(-1), null, Start);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.TimesInvalid);
        slot.StartsAt.ShouldBe(Start);
        slot.EndsAt.ShouldBe(Start.AddHours(2));
    }

    [Fact]
    public void Reschedule_WhenCancelled_IsRefused()
    {
        // Buyers have been told it is not happening and their tickets voided; moving it would
        // bring back an occurrence nobody holds a ticket for.
        var slot = CreateSlot().Value;
        slot.Cancel();

        var result = slot.Reschedule(Start.AddDays(1), Start.AddDays(1).AddHours(2), null, Start.AddDays(1));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.CancelledIsReadOnly);
    }

    [Fact]
    public void Cancel_IsIdempotent()
    {
        var slot = CreateSlot().Value;

        slot.Cancel().IsSuccess.ShouldBeTrue();
        slot.Cancel().IsSuccess.ShouldBeTrue();
        slot.Status.ShouldBe(SlotStatus.Cancelled);
    }

    private static Domain.Common.Result<Slot> CreateSlot(
        DateTimeOffset? salesOpenAt = null,
        DateTimeOffset? salesCloseAt = null) =>
        Slot.Create(
            Org,
            ProductId,
            Start,
            Start.AddHours(2),
            salesOpenAt,
            salesCloseAt ?? Start);
}
