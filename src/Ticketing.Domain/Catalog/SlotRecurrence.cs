using Ticketing.Domain.Common;

namespace Ticketing.Domain.Catalog;

/// <summary>
/// A rule describing a run of slots, e.g. "every 30 minutes from 09:00 to 17:00, daily for 90
/// days" (docs/design/phase1.md section 12.4).
/// </summary>
/// <param name="StartDate">First date in the run, in the venue's local calendar. Inclusive.</param>
/// <param name="EndDate">Last date in the run, in the venue's local calendar. Inclusive.</param>
/// <param name="FirstStartTime">Local wall-clock time of the first slot on each date.</param>
/// <param name="LastStartTime">
/// Local wall-clock time past which no further slot starts on a date. The last slot starts at or
/// before this time, so 09:00 to 17:00 every 30 minutes yields a 17:00 start.
/// </param>
/// <param name="IntervalMinutes">
/// Gap between consecutive slot starts on one date. Zero means one slot per date, at
/// <paramref name="FirstStartTime"/>.
/// </param>
/// <param name="DurationMinutes">How long each slot runs.</param>
/// <param name="DaysOfWeek">
/// Local weekdays the run covers. Empty means every day.
/// </param>
/// <param name="SalesOpenMinutesBeforeStart">
/// How long before a slot starts its sales window opens, or null for "already open".
/// </param>
/// <param name="SalesCloseMinutesBeforeStart">
/// How long before a slot starts its sales window closes. Zero closes sales at the start time;
/// a negative value keeps them open past it, for walk-ups.
/// </param>
public sealed record SlotRecurrence(
    DateOnly StartDate,
    DateOnly EndDate,
    TimeOnly FirstStartTime,
    TimeOnly LastStartTime,
    int IntervalMinutes,
    int DurationMinutes,
    IReadOnlySet<DayOfWeek> DaysOfWeek,
    int? SalesOpenMinutesBeforeStart,
    int SalesCloseMinutesBeforeStart)
{
    /// <summary>
    /// Most slots a single synchronous request may generate.
    /// </summary>
    /// <remarks>
    /// Spec section 12.4 runs large batches as a worker job, which arrives with the worker in
    /// M4. Until then the API generates the batch in the request and refuses anything larger
    /// than this, rather than holding a transaction open for an unbounded insert. The ceiling
    /// covers the spec's own example: every 30 minutes, 09:00 to 17:00, daily for 90 days is
    /// 1,530 slots.
    /// </remarks>
    public const int MaxSlotsPerRequest = 2_000;

    /// <summary>Longest run a single rule may span, in local days.</summary>
    public const int MaxDays = 400;

    /// <summary>
    /// Expands this rule into concrete UTC instants.
    /// </summary>
    /// <param name="timeZone">The venue's time zone, which the local times are read in.</param>
    /// <returns>
    /// The occurrences in ascending start order, or a validation error. Never empty on success:
    /// a rule that matches no date is refused rather than silently creating nothing.
    /// </returns>
    /// <remarks>
    /// Local wall-clock times are converted per date rather than by adding 24 hours, so a run
    /// that crosses a daylight saving boundary keeps its local start time: a 09:00 opening stays
    /// 09:00 to staff and buyers, even though its UTC instant shifts by an hour.
    ///
    /// Two boundary cases follow from that:
    /// <list type="bullet">
    /// <item><description>
    /// A local time that does not exist, because the clocks sprang forward over it, is skipped.
    /// There is no instant to sell.
    /// </description></item>
    /// <item><description>
    /// A local time that happens twice, because the clocks fell back, resolves to the first of
    /// the two instants. That is the ordinary reading of a published schedule.
    /// </description></item>
    /// </list>
    /// </remarks>
    public Result<IReadOnlyList<SlotOccurrence>> Expand(TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);

        var validation = Validate();
        if (validation.IsFailure)
        {
            return Result<IReadOnlyList<SlotOccurrence>>.Failure(validation.Error);
        }

        var occurrences = new List<SlotOccurrence>();
        var duration = TimeSpan.FromMinutes(DurationMinutes);

        for (var date = StartDate; date <= EndDate; date = date.AddDays(1))
        {
            if (DaysOfWeek.Count > 0 && !DaysOfWeek.Contains(date.DayOfWeek))
            {
                continue;
            }

            foreach (var localStart in StartTimesOn(date))
            {
                // A wall-clock time the clocks skipped over has no instant to sell.
                if (timeZone.IsInvalidTime(localStart))
                {
                    continue;
                }

                var startsAt = ToUtc(localStart, timeZone);
                var endsAt = startsAt + duration;

                occurrences.Add(new SlotOccurrence(
                    startsAt,
                    endsAt,
                    SalesOpenMinutesBeforeStart is { } open
                        ? startsAt - TimeSpan.FromMinutes(open)
                        : null,
                    startsAt - TimeSpan.FromMinutes(SalesCloseMinutesBeforeStart)));

                if (occurrences.Count > MaxSlotsPerRequest)
                {
                    return Result<IReadOnlyList<SlotOccurrence>>.Failure(SlotErrors.BatchTooLarge);
                }
            }
        }

        if (occurrences.Count == 0)
        {
            return Result<IReadOnlyList<SlotOccurrence>>.Failure(SlotErrors.RecurrenceMatchesNothing);
        }

        // Dates are walked in order, but a DST shift can move a later local time to an earlier
        // instant, so the list is sorted rather than assumed ordered.
        occurrences.Sort((left, right) => left.StartsAt.CompareTo(right.StartsAt));

        return Result<IReadOnlyList<SlotOccurrence>>.Success(occurrences);
    }

    private Result Validate()
    {
        if (EndDate < StartDate)
        {
            return Result.Failure(SlotErrors.RecurrenceDatesInvalid);
        }

        if (StartDate.DayNumber + MaxDays < EndDate.DayNumber)
        {
            return Result.Failure(SlotErrors.RecurrenceTooLong);
        }

        if (LastStartTime < FirstStartTime)
        {
            return Result.Failure(SlotErrors.RecurrenceTimesInvalid);
        }

        if (IntervalMinutes < 0 || (IntervalMinutes == 0 && LastStartTime != FirstStartTime))
        {
            // A zero interval with a window would otherwise loop forever.
            return Result.Failure(SlotErrors.RecurrenceIntervalInvalid);
        }

        if (DurationMinutes <= 0 || DurationMinutes > (int)TimeSpan.FromDays(1).TotalMinutes)
        {
            return Result.Failure(SlotErrors.DurationInvalid);
        }

        if (SalesOpenMinutesBeforeStart is { } open
            && (open < 0 || open <= SalesCloseMinutesBeforeStart))
        {
            // Sales must open strictly before they close.
            return Result.Failure(SlotErrors.SalesWindowInvalid);
        }

        return Result.Success();
    }

    private IEnumerable<DateTime> StartTimesOn(DateOnly date)
    {
        if (IntervalMinutes == 0)
        {
            yield return date.ToDateTime(FirstStartTime, DateTimeKind.Unspecified);
            yield break;
        }

        for (var time = FirstStartTime;
             time <= LastStartTime;
             time = time.AddMinutes(IntervalMinutes))
        {
            yield return date.ToDateTime(time, DateTimeKind.Unspecified);

            // TimeOnly wraps at midnight, so a late window with a large interval would
            // otherwise restart the day.
            if (time.AddMinutes(IntervalMinutes) < time)
            {
                yield break;
            }
        }
    }

    private static DateTimeOffset ToUtc(DateTime localStart, TimeZoneInfo timeZone)
    {
        if (!timeZone.IsAmbiguousTime(localStart))
        {
            return new DateTimeOffset(localStart, timeZone.GetUtcOffset(localStart))
                .ToUniversalTime();
        }

        // The clocks fell back, so this wall-clock time happens twice. The larger offset is the
        // earlier instant, which is the first of the two and what a published schedule means.
        var offsets = timeZone.GetAmbiguousTimeOffsets(localStart);
        var earliest = offsets[0];
        foreach (var offset in offsets)
        {
            if (offset > earliest)
            {
                earliest = offset;
            }
        }

        return new DateTimeOffset(localStart, earliest).ToUniversalTime();
    }
}

/// <summary>One expanded occurrence from a <see cref="SlotRecurrence"/>, in UTC.</summary>
/// <param name="StartsAt">When the occurrence starts.</param>
/// <param name="EndsAt">When it ends.</param>
/// <param name="SalesOpenAt">When its sales window opens, or null for already open.</param>
/// <param name="SalesCloseAt">When its sales window closes.</param>
public sealed record SlotOccurrence(
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    DateTimeOffset? SalesOpenAt,
    DateTimeOffset SalesCloseAt);
