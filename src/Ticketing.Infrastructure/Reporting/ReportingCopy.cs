namespace Ticketing.Infrastructure.Reporting;

/// <summary>How far the reporting database has copied one shard.</summary>
/// <remarks>
/// Used in the reporting database only. No row means the first copy of that shard is not complete.
/// </remarks>
internal sealed class ReportingCopy
{
    /// <summary>The shard's name.</summary>
    public string ShardName { get; init; } = string.Empty;

    /// <summary>The shard's change tracking version when the last pass started.</summary>
    public long Version { get; init; }

    /// <summary>The same for the pass before it, which is where the next pass starts.</summary>
    public long PreviousVersion { get; init; }

    /// <summary>When the last complete pass started. Everything older is in the copy.</summary>
    public DateTimeOffset CopiedAt { get; init; }
}
