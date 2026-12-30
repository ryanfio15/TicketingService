namespace Ticketing.Infrastructure.Sharding;

/// <summary>Where a shard is in its life (docs/design/phase2-scale-out.md section 5).</summary>
public enum ShardState
{
    /// <summary>Being created. Nothing uses it yet.</summary>
    Provisioning,

    /// <summary>Works, and holds nothing.</summary>
    Ready,

    /// <summary>Holds events and gets new ones.</summary>
    Active,

    /// <summary>Gets no new events. Those it has move away.</summary>
    Draining,

    /// <summary>Has no events. Old copies of some may still be there.</summary>
    Empty,

    /// <summary>Backed up, and the backup was restored and compared. Nothing uses it any more.</summary>
    Archived,

    /// <summary>Deleted. The row stays, so that its name is never used again.</summary>
    Removed,
}
