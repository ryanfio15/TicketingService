using Shouldly;
using Ticketing.Domain.Catalog;

namespace Ticketing.UnitTests.Catalog;

/// <summary>
/// Expanding a recurrence rule into slots. Test-first territory: this decides what is on sale
/// and when, and a daylight saving slip would put a showing on sale an hour out.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SlotRecurrenceTests
{
    private static readonly TimeZoneInfo NewYork =
        TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    [Fact]
    public void Expand_EveryThirtyMinutes_CoversTheWholeWindowInclusive()
    {
        // The spec's own example shape: 09:00 to 17:00 every 30 minutes is 17 starts, because
        // the last start time is included.
        var rule = Rule(
            first: new TimeOnly(9, 0),
            last: new TimeOnly(17, 0),
            intervalMinutes: 30);

        var result = rule.Expand(Utc);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Count.ShouldBe(17);
        result.Value[0].StartsAt.ShouldBe(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        result.Value[^1].StartsAt.ShouldBe(new DateTimeOffset(2027, 3, 1, 17, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Expand_WithZeroInterval_CreatesOneSlotPerDate()
    {
        var rule = Rule(
            first: new TimeOnly(19, 30),
            last: new TimeOnly(19, 30),
            intervalMinutes: 0,
            endDate: new DateOnly(2027, 3, 3));

        var result = rule.Expand(Utc);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Count.ShouldBe(3);
        result.Value.ShouldAllBe(o => o.StartsAt.Hour == 19 && o.StartsAt.Minute == 30);
    }

    [Fact]
    public void Expand_WithDaysOfWeek_SkipsOtherDays()
    {
        // 1 March 2027 is a Monday; one week covers two Mondays and one Friday each.
        var rule = Rule(
            endDate: new DateOnly(2027, 3, 8),
            intervalMinutes: 0,
            last: new TimeOnly(9, 0),
            daysOfWeek: new HashSet<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Friday });

        var result = rule.Expand(Utc);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Count.ShouldBe(3);
        result.Value.ShouldAllBe(o =>
            o.StartsAt.DayOfWeek == DayOfWeek.Monday || o.StartsAt.DayOfWeek == DayOfWeek.Friday);
    }

    [Fact]
    public void Expand_AcrossSpringForward_KeepsTheLocalStartTime()
    {
        // US clocks spring forward on 14 March 2027. A 09:00 local opening must stay 09:00 to
        // staff and buyers, so its UTC instant moves from 14:00 to 13:00.
        var rule = Rule(
            startDate: new DateOnly(2027, 3, 13),
            endDate: new DateOnly(2027, 3, 15),
            first: new TimeOnly(9, 0),
            last: new TimeOnly(9, 0),
            intervalMinutes: 0);

        var result = rule.Expand(NewYork);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Count.ShouldBe(3);

        result.Value[0].StartsAt.ShouldBe(new DateTimeOffset(2027, 3, 13, 14, 0, 0, TimeSpan.Zero));
        result.Value[1].StartsAt.ShouldBe(new DateTimeOffset(2027, 3, 14, 13, 0, 0, TimeSpan.Zero));
        result.Value[2].StartsAt.ShouldBe(new DateTimeOffset(2027, 3, 15, 13, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Expand_OverASkippedLocalHour_OmitsTheSlotThatCannotHappen()
    {
        // On 14 March 2027 New York goes 01:59 -> 03:00, so 02:00 and 02:30 never occur. A run
        // from 01:00 to 03:00 every 30 minutes yields 01:00, 01:30, 03:00 only.
        var rule = Rule(
            startDate: new DateOnly(2027, 3, 14),
            endDate: new DateOnly(2027, 3, 14),
            first: new TimeOnly(1, 0),
            last: new TimeOnly(3, 0),
            intervalMinutes: 30);

        var result = rule.Expand(NewYork);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Count.ShouldBe(3);

        var localStarts = result.Value
            .Select(o => TimeZoneInfo.ConvertTime(o.StartsAt, NewYork).TimeOfDay)
            .ToList();

        localStarts.ShouldBe(
        [
            new TimeSpan(1, 0, 0),
            new TimeSpan(1, 30, 0),
            new TimeSpan(3, 0, 0),
        ]);
    }

    [Fact]
    public void Expand_OverARepeatedLocalHour_TakesTheFirstOccurrence()
    {
        // On 7 November 2027 New York repeats 01:00 to 01:59. A published 01:30 showing means
        // the first one, which is the earlier UTC instant, still on daylight time.
        var rule = Rule(
            startDate: new DateOnly(2027, 11, 7),
            endDate: new DateOnly(2027, 11, 7),
            first: new TimeOnly(1, 30),
            last: new TimeOnly(1, 30),
            intervalMinutes: 0);

        var result = rule.Expand(NewYork);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Count.ShouldBe(1);

        // 01:30 EDT is 05:30 UTC; the second occurrence, 01:30 EST, would be 06:30 UTC.
        result.Value[0].StartsAt.ShouldBe(new DateTimeOffset(2027, 11, 7, 5, 30, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Expand_SetsTheSalesWindowRelativeToEachStart()
    {
        var rule = Rule(
            first: new TimeOnly(19, 30),
            last: new TimeOnly(19, 30),
            intervalMinutes: 0,
            salesOpenMinutesBeforeStart: 60 * 24 * 7,
            salesCloseMinutesBeforeStart: 30);

        var result = rule.Expand(Utc);

        result.IsSuccess.ShouldBeTrue();

        var occurrence = result.Value[0];
        occurrence.SalesOpenAt.ShouldBe(occurrence.StartsAt.AddDays(-7));
        occurrence.SalesCloseAt.ShouldBe(occurrence.StartsAt.AddMinutes(-30));
    }

    [Fact]
    public void Expand_WithNoSalesOpenOffset_LeavesSalesAlreadyOpen()
    {
        var result = Rule(intervalMinutes: 0, last: new TimeOnly(9, 0)).Expand(Utc);

        result.IsSuccess.ShouldBeTrue();
        result.Value[0].SalesOpenAt.ShouldBeNull();
    }

    [Fact]
    public void Expand_WithNegativeCloseOffset_KeepsSalesOpenPastTheStart()
    {
        // Walk-up sales after the doors open.
        var result = Rule(
            intervalMinutes: 0,
            last: new TimeOnly(9, 0),
            salesCloseMinutesBeforeStart: -45).Expand(Utc);

        result.IsSuccess.ShouldBeTrue();
        result.Value[0].SalesCloseAt.ShouldBe(result.Value[0].StartsAt.AddMinutes(45));
    }

    [Fact]
    public void Expand_SetsTheDurationOnEveryOccurrence()
    {
        var result = Rule(intervalMinutes: 0, last: new TimeOnly(9, 0), durationMinutes: 150)
            .Expand(Utc);

        result.IsSuccess.ShouldBeTrue();
        (result.Value[0].EndsAt - result.Value[0].StartsAt).ShouldBe(TimeSpan.FromMinutes(150));
    }

    [Fact]
    public void Expand_WhenTheRuleWouldExceedTheBatchCeiling_IsRefused()
    {
        // Every minute for a year is far past what one synchronous request may create.
        var rule = Rule(
            endDate: new DateOnly(2027, 12, 31),
            first: new TimeOnly(0, 0),
            last: new TimeOnly(23, 59),
            intervalMinutes: 1);

        var result = rule.Expand(Utc);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.BatchTooLarge);
    }

    [Fact]
    public void Expand_AtTheBatchCeiling_IsAllowed()
    {
        // 2000 slots exactly: 100 days of 20 hourly starts.
        var rule = Rule(
            endDate: new DateOnly(2027, 3, 1).AddDays(99),
            first: new TimeOnly(0, 0),
            last: new TimeOnly(19, 0),
            intervalMinutes: 60);

        var result = rule.Expand(Utc);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Count.ShouldBe(SlotRecurrence.MaxSlotsPerRequest);
    }

    [Fact]
    public void Expand_WithDaysOfWeekThatNeverMatch_ReturnsMatchesNothing()
    {
        // Creating nothing silently would look like success to the caller.
        var rule = Rule(
            endDate: new DateOnly(2027, 3, 2),
            intervalMinutes: 0,
            last: new TimeOnly(9, 0),
            daysOfWeek: new HashSet<DayOfWeek> { DayOfWeek.Saturday });

        var result = rule.Expand(Utc);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.RecurrenceMatchesNothing);
    }

    [Fact]
    public void Expand_WithEndBeforeStart_ReturnsDatesInvalid()
    {
        var rule = Rule(endDate: new DateOnly(2027, 2, 1));

        var result = rule.Expand(Utc);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.RecurrenceDatesInvalid);
    }

    [Fact]
    public void Expand_SpanningMoreThanTheDayCeiling_ReturnsTooLong()
    {
        var rule = Rule(
            endDate: new DateOnly(2027, 3, 1).AddDays(SlotRecurrence.MaxDays + 1),
            intervalMinutes: 0,
            last: new TimeOnly(9, 0));

        var result = rule.Expand(Utc);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.RecurrenceTooLong);
    }

    [Fact]
    public void Expand_WithLastBeforeFirst_ReturnsTimesInvalid()
    {
        var rule = Rule(first: new TimeOnly(17, 0), last: new TimeOnly(9, 0));

        var result = rule.Expand(Utc);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.RecurrenceTimesInvalid);
    }

    [Fact]
    public void Expand_WithZeroIntervalAcrossAWindow_ReturnsIntervalInvalid()
    {
        // Would otherwise never advance past the first start time.
        var rule = Rule(first: new TimeOnly(9, 0), last: new TimeOnly(17, 0), intervalMinutes: 0);

        var result = rule.Expand(Utc);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.RecurrenceIntervalInvalid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    [InlineData(1441)]
    public void Expand_WithUnusableDuration_ReturnsDurationInvalid(int durationMinutes)
    {
        var rule = Rule(
            intervalMinutes: 0,
            last: new TimeOnly(9, 0),
            durationMinutes: durationMinutes);

        var result = rule.Expand(Utc);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.DurationInvalid);
    }

    [Fact]
    public void Expand_WithSalesOpeningAfterItCloses_ReturnsSalesWindowInvalid()
    {
        var rule = Rule(
            intervalMinutes: 0,
            last: new TimeOnly(9, 0),
            salesOpenMinutesBeforeStart: 10,
            salesCloseMinutesBeforeStart: 30);

        var result = rule.Expand(Utc);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.SalesWindowInvalid);
    }

    [Fact]
    public void Expand_ReturnsOccurrencesInAscendingStartOrder()
    {
        var rule = Rule(
            endDate: new DateOnly(2027, 3, 20),
            first: new TimeOnly(9, 0),
            last: new TimeOnly(17, 0),
            intervalMinutes: 120);

        var result = rule.Expand(NewYork);

        result.IsSuccess.ShouldBeTrue();
        result.Value
            .Select(o => o.StartsAt)
            .ShouldBe(result.Value.Select(o => o.StartsAt).OrderBy(s => s));
    }

    private static SlotRecurrence Rule(
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        TimeOnly? first = null,
        TimeOnly? last = null,
        int intervalMinutes = 30,
        int durationMinutes = 60,
        IReadOnlySet<DayOfWeek>? daysOfWeek = null,
        int? salesOpenMinutesBeforeStart = null,
        int salesCloseMinutesBeforeStart = 0) =>
        new(
            startDate ?? new DateOnly(2027, 3, 1),
            endDate ?? new DateOnly(2027, 3, 1),
            first ?? new TimeOnly(9, 0),
            last ?? new TimeOnly(17, 0),
            intervalMinutes,
            durationMinutes,
            daysOfWeek ?? new HashSet<DayOfWeek>(),
            salesOpenMinutesBeforeStart,
            salesCloseMinutesBeforeStart);
}
