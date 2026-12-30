namespace Ticketing.Infrastructure.Sharding;

/// <summary>How far moving a slice has got.</summary>
public enum SliceMoveState
{
    /// <summary>Waiting for its first or next attempt.</summary>
    Requested,

    /// <summary>Being carried out, or left unfinished by a process that stopped.</summary>
    Running,

    /// <summary>The slice is on its new shard.</summary>
    Done,

    /// <summary>Given up. The slice stayed where it was.</summary>
    Cancelled,
}
