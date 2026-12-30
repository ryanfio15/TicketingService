namespace Ticketing.Application.Sharding.Planning;

/// <summary>One thing to do.</summary>
/// <param name="Action">What.</param>
/// <param name="Reason">Why, for the record.</param>
/// <param name="Shard">The shard, or for a move the one it goes to. None for a new one.</param>
/// <param name="Slice">The slice to move.</param>
public sealed record ShardDecision(ShardAction Action, string Reason, string? Shard = null, int? Slice = null);
