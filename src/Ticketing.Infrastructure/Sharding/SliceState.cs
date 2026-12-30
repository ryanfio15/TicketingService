namespace Ticketing.Infrastructure.Sharding;

/// <summary>What a shard may do with a slice (docs/design/phase2-scale-out.md sections 4 and 5).</summary>
internal enum SliceState
{
    /// <summary>Being copied to this shard. Its rows are hidden until the copy is complete.</summary>
    Arriving,

    /// <summary>This shard sells it.</summary>
    Owned,

    /// <summary>About to move. New requests wait; the ones already running may still finish.</summary>
    Closing,

    /// <summary>Nothing may be changed while the last changes are copied.</summary>
    Frozen,

    /// <summary>Another shard owns it now. The rows left here are hidden.</summary>
    Moved,
}
