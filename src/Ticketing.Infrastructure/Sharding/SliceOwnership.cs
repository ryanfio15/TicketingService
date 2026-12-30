namespace Ticketing.Infrastructure.Sharding;

/// <summary>A shard's own record of which slices it may sell.</summary>
/// <remarks>
/// The directory says where to look, and a process may remember an old answer. This row decides: every
/// write locks it and checks it first (<see cref="SliceGuard"/>). The first slice has no row, because it
/// cannot move.
/// </remarks>
internal sealed class SliceOwnership
{
    /// <summary>The slice number, as carried in ids.</summary>
    public int SliceId { get; init; }

    /// <summary>What this shard may do with it.</summary>
    public SliceState State { get; init; }

    /// <summary>Goes up by one with every move. The highest one is the current owner.</summary>
    public long Epoch { get; init; }

    /// <summary>When the state last changed, in UTC.</summary>
    public DateTimeOffset ChangedAt { get; init; }
}
