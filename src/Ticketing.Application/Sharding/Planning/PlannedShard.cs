namespace Ticketing.Application.Sharding.Planning;

/// <summary>What the planner knows about one shard.</summary>
/// <param name="Name">Its name.</param>
/// <param name="State">Where it is in its life.</param>
/// <param name="RatedOrdersPerSecond">How many orders per second it can carry.</param>
/// <param name="CanBeEmptied">Whether it may be emptied to save resources.</param>
/// <param name="QuietSince">Since when it has had little to do, in UTC, if it has.</param>
/// <param name="IsInAMove">Whether an event is moving to or from it.</param>
public sealed record PlannedShard(
    string Name,
    ShardState State,
    int RatedOrdersPerSecond,
    bool CanBeEmptied = true,
    DateTimeOffset? QuietSince = null,
    bool IsInAMove = false);
