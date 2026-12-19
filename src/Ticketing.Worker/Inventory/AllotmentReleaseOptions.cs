using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Inventory;

/// <summary>Settings for the allotment release job (docs/design/phase1.md section 6).</summary>
public sealed class AllotmentReleaseOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "AllotmentRelease";

    /// <summary>How often the job runs, in seconds.</summary>
    /// <remarks>
    /// A minute by default, far less often than the hold sweep. A release time is a planned moment
    /// hours ahead, so a minute of lateness is unnoticeable — unlike a hold, where a minute is a
    /// buyer looking at a slot that says sold out.
    /// </remarks>
    [Range(5, 3_600)]
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>Most allotments released per pass.</summary>
    [Range(1, 5_000)]
    public int BatchSize { get; set; } = 500;

    /// <summary>Most passes one tick may run before waiting for the next interval.</summary>
    [Range(1, 100)]
    public int MaxPassesPerTick { get; set; } = 10;
}
