namespace Ticketing.Application.Sharding.Planning;

/// <summary>What the planner knows about one event, or about everything else in a slice.</summary>
/// <param name="Slice">Its slice.</param>
/// <param name="Shard">The shard it is on, or is moving to.</param>
/// <param name="Openings">Its sales openings, from an hour ago on.</param>
/// <param name="MeasuredOrdersPerSecond">How many orders per second it had in the last minutes.</param>
/// <param name="LastMovedAt">When it last moved, in UTC, if it did.</param>
/// <param name="IsMoving">Whether a move is under way or waiting.</param>
public sealed record PlannedEvent(
    int Slice,
    string Shard,
    IReadOnlyList<PlannedOpening> Openings,
    double MeasuredOrdersPerSecond = 0,
    DateTimeOffset? LastMovedAt = null,
    bool IsMoving = false);
