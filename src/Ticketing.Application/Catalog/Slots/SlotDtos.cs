using Ticketing.Domain.Catalog;

namespace Ticketing.Application.Catalog.Slots;

/// <summary>
/// Request to create a product's slots in bulk from a recurrence rule.
/// </summary>
/// <param name="StartDate">First local date in the run, inclusive, as <c>yyyy-MM-dd</c>.</param>
/// <param name="EndDate">Last local date in the run, inclusive.</param>
/// <param name="FirstStartTime">Local wall-clock time of the first slot each day, as <c>HH:mm</c>.</param>
/// <param name="LastStartTime">
/// Local time past which no further slot starts that day. Included, so 09:00 to 17:00 every 30
/// minutes produces a 17:00 start.
/// </param>
/// <param name="IntervalMinutes">
/// Minutes between consecutive starts. Zero creates one slot per day, at
/// <paramref name="FirstStartTime"/>.
/// </param>
/// <param name="DurationMinutes">How long each slot runs.</param>
/// <param name="DaysOfWeek">
/// Local weekdays to cover. Omit or leave empty for every day.
/// </param>
/// <param name="SalesOpenMinutesBeforeStart">
/// How long before each start its sales window opens. Omit to leave sales already open.
/// </param>
/// <param name="SalesCloseMinutesBeforeStart">
/// How long before each start its sales window closes. Zero closes at the start time; a negative
/// value keeps sales open past it, for walk-ups.
/// </param>
/// <remarks>
/// All times are read in the venue's time zone and stored as UTC. A run crossing a daylight
/// saving boundary keeps its local start time, so a 09:00 opening stays 09:00 either side.
/// </remarks>
public sealed record CreateSlotsRequest(
    DateOnly StartDate,
    DateOnly EndDate,
    TimeOnly FirstStartTime,
    TimeOnly LastStartTime,
    int IntervalMinutes,
    int DurationMinutes,
    IReadOnlyList<DayOfWeek>? DaysOfWeek,
    int? SalesOpenMinutesBeforeStart,
    int SalesCloseMinutesBeforeStart);

/// <summary>Request to move one slot and its sales window.</summary>
/// <param name="StartsAt">New start instant, in UTC.</param>
/// <param name="EndsAt">New end instant, in UTC.</param>
/// <param name="SalesOpenAt">New sales open instant, or null to leave sales already open.</param>
/// <param name="SalesCloseAt">New sales close instant.</param>
/// <remarks>
/// Absolute instants rather than offsets: moving one occurrence is a correction to that
/// occurrence, not a change to the rule that generated it.
/// </remarks>
public sealed record UpdateSlotRequest(
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    DateTimeOffset? SalesOpenAt,
    DateTimeOffset SalesCloseAt);

/// <summary>A slot as returned by the API.</summary>
/// <param name="Id">Identity.</param>
/// <param name="ProductId">Owning product.</param>
/// <param name="StartsAt">When the occurrence starts, in UTC.</param>
/// <param name="EndsAt">When it ends, in UTC.</param>
/// <param name="SalesOpenAt">When sales open, or null when already open.</param>
/// <param name="SalesCloseAt">When sales close.</param>
/// <param name="Status">Scheduled or Cancelled.</param>
/// <param name="ETag">Concurrency token. Send it back in <c>If-Match</c> on updates.</param>
public sealed record SlotResponse(
    Guid Id,
    Guid ProductId,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    DateTimeOffset? SalesOpenAt,
    DateTimeOffset SalesCloseAt,
    SlotStatus Status,
    string ETag);

/// <summary>The outcome of a bulk slot create.</summary>
/// <param name="Created">How many slots were created.</param>
/// <param name="FirstStartsAt">Start of the earliest slot created.</param>
/// <param name="LastStartsAt">Start of the latest slot created.</param>
/// <remarks>
/// A count and a range rather than the slots themselves: a single request may create up to
/// 2,000, and the caller can page through <c>GET /products/{id}/slots</c> for the detail.
/// </remarks>
public sealed record CreateSlotsResponse(
    int Created,
    DateTimeOffset FirstStartsAt,
    DateTimeOffset LastStartsAt);
