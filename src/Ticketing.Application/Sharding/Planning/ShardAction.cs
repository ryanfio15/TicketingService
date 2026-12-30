namespace Ticketing.Application.Sharding.Planning;

/// <summary>What the planner can decide to do.</summary>
public enum ShardAction
{
    /// <summary>Create one more shard.</summary>
    Add,

    /// <summary>Let a ready shard have events.</summary>
    Activate,

    /// <summary>Use a shard again that was being emptied or is empty.</summary>
    Resume,

    /// <summary>Stop giving a shard events, and move away those it has.</summary>
    Drain,

    /// <summary>Move an event to another shard.</summary>
    Move,

    /// <summary>Nothing can be done, and a person should know.</summary>
    Warn,
}
