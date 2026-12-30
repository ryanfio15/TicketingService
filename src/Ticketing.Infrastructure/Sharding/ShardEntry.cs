using Ticketing.Application.Sharding;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>One shard in the control database's list.</summary>
/// <remarks>
/// It holds no address and no password: those come from the settings, which turn the name into a connection
/// string (<see cref="ShardPoolOptions"/>).
/// </remarks>
internal sealed class ShardEntry
{
    /// <summary>The longest name.</summary>
    public const int MaxNameLength = 64;

    /// <summary>Its name.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Where it is in its life.</summary>
    public ShardState State { get; init; }

    /// <summary>How many orders per second it can carry.</summary>
    public int RatedOrdersPerSecond { get; init; }

    /// <summary>Whether it is listed in the settings by itself, and so was not created here.</summary>
    public bool IsConfigured { get; init; }

    /// <summary>When it was added, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When its state last changed, in UTC.</summary>
    public DateTimeOffset ChangedAt { get; init; }

    /// <summary>Its last backup, which was restored and compared.</summary>
    public string? BackupPath { get; init; }

    /// <summary>Who allowed it to be deleted.</summary>
    public string? RemovalApprovedBy { get; init; }

    /// <summary>When that was, in UTC.</summary>
    public DateTimeOffset? RemovalApprovedAt { get; init; }

    /// <summary>How many orders per second its events are expected to get at most in the next day.</summary>
    public int PlannedOrdersPerSecond { get; init; }

    /// <summary>Since when it has had little to do, in UTC, if it has.</summary>
    public DateTimeOffset? QuietSince { get; init; }

    /// <summary>What keeps it from its next state, if anything.</summary>
    public string? Note { get; init; }
}
