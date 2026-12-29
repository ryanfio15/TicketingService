using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Reporting;

/// <summary>Settings for the copy to the reporting database (ADR 0021).</summary>
public sealed class ReportingCopyOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "ReportingCopy";

    /// <summary>How often every shard's changes are copied, in seconds.</summary>
    /// <remarks>About how far behind lists and reports are.</remarks>
    [Range(1, 3_600)]
    public int IntervalSeconds { get; set; } = 2;
}
