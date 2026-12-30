namespace Ticketing.Infrastructure.Sharding;

/// <summary>How much of a table has to be the same on both shards before a slice may switch.</summary>
internal enum SliceCheck
{
    /// <summary>Not compared.</summary>
    Nothing,

    /// <summary>The number of rows. Other jobs may still mark these rows as sent.</summary>
    Count,

    /// <summary>The number of rows and a checksum over all their columns.</summary>
    Everything,
}
