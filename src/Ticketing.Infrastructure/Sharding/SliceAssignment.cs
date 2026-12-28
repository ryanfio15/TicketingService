namespace Ticketing.Infrastructure.Sharding;

/// <summary>One line of the shard directory: where a slice lives.</summary>
/// <remarks>Used in the control database only. The table is empty on every other shard.</remarks>
internal sealed class SliceAssignment
{
    /// <summary>The slice number, as carried in ids.</summary>
    public int Id { get; init; }

    /// <summary>Name of the shard holding it.</summary>
    public string ShardName { get; init; } = string.Empty;

    /// <summary>When it was created, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; init; }
}
