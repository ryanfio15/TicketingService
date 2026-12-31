namespace Ticketing.Infrastructure.Sharding;

/// <summary>The points of a move where a process can stop. Tests stop it at each of them.</summary>
internal enum SliceMoveStep
{
    /// <summary>The target knows that the slice is coming.</summary>
    Announced,

    /// <summary>Part of the rows are copied.</summary>
    PartlyCopied,

    /// <summary>Every row was copied once.</summary>
    Copied,

    /// <summary>The copies were compared once while the slice was still selling.</summary>
    Verified,

    /// <summary>New requests wait.</summary>
    Closed,

    /// <summary>Nothing can change any more.</summary>
    Frozen,

    /// <summary>Both copies are the same.</summary>
    Compared,

    /// <summary>The source has given the slice up. From here the move can only be completed.</summary>
    GivenUp,

    /// <summary>The target sells it.</summary>
    Owned,

    /// <summary>The directory names the target.</summary>
    Listed,

    /// <summary>The reporting copy will read the rows again.</summary>
    Reported,
}
