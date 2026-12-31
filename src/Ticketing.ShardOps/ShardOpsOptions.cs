using System.ComponentModel.DataAnnotations;

namespace Ticketing.ShardOps;

/// <summary>How often the work an operator asked for is looked at (ADR 0028).</summary>
public sealed class ShardOpsOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "ShardOps";

    /// <summary>Seconds between two looks.</summary>
    /// <remarks>
    /// This is how long an operator waits for a move or a new database to <em>begin</em>, not how long it
    /// takes. A move of a big event runs for minutes beside these passes.
    /// </remarks>
    [Range(1, 3_600)]
    public int IntervalSeconds { get; set; } = 30;
}
