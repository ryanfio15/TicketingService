namespace Ticketing.Infrastructure.Sharding;

/// <summary>One slice to be moved from one shard to another.</summary>
/// <remarks>Used in the control database only. Rows are kept, as the history of what moved and why.</remarks>
internal sealed class SliceMove
{
    /// <summary>The longest error that is kept.</summary>
    public const int MaxErrorLength = 2_000;

    /// <summary>Counts up.</summary>
    public int Id { get; init; }

    /// <summary>The slice.</summary>
    public int SliceId { get; init; }

    /// <summary>Name of the shard it was on.</summary>
    public string SourceShard { get; init; } = string.Empty;

    /// <summary>Name of the shard it goes to.</summary>
    public string TargetShard { get; init; } = string.Empty;

    /// <summary>How far it has got.</summary>
    public SliceMoveState State { get; init; }

    /// <summary>Why it was requested.</summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>
    /// The target's change tracking version before the first row was copied. The reporting copy has to start
    /// again from here, because it did not see the rows while they were hidden.
    /// </summary>
    public long? ArrivalVersion { get; init; }

    /// <summary>Attempts so far.</summary>
    public int AttemptCount { get; init; }

    /// <summary>Why the last attempt failed.</summary>
    public string? LastError { get; init; }

    /// <summary>How long buyers of this event had to wait, in milliseconds.</summary>
    public int? PausedMilliseconds { get; init; }

    /// <summary>When it was requested, in UTC.</summary>
    public DateTimeOffset RequestedAt { get; init; }

    /// <summary>When the next attempt may start, in UTC.</summary>
    public DateTimeOffset NextAttemptAt { get; init; }

    /// <summary>When it was done or given up, in UTC.</summary>
    public DateTimeOffset? CompletedAt { get; init; }
}
