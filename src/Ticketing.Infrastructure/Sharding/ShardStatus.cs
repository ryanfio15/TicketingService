using Ticketing.Application.Sharding;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>A shard on the list, for those who decide about it.</summary>
public sealed class ShardStatus
{
    /// <summary>Its name.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Where it is in its life.</summary>
    public ShardState State { get; init; }

    /// <summary>How many orders per second it can carry.</summary>
    public int RatedOrdersPerSecond { get; init; }

    /// <summary>When its state last changed, in UTC.</summary>
    public DateTimeOffset ChangedAt { get; init; }

    /// <summary>Its last backup, which was restored and compared.</summary>
    public string? BackupPath { get; init; }

    /// <summary>Who allowed it to be deleted.</summary>
    public string? RemovalApprovedBy { get; init; }

    /// <summary>What keeps it from its next state, if anything.</summary>
    public string? Note { get; init; }

    /// <summary>How many slices it has.</summary>
    public int Slices { get; init; }
}
