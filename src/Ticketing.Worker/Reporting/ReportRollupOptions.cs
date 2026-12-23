using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Reporting;

/// <summary>Settings for the report rollup pass (docs/design/phase1.md sections 12.7 and 13).</summary>
public sealed class ReportRollupOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "ReportRollup";

    /// <summary>How often the pass runs, in seconds.</summary>
    /// <remarks>
    /// Spec section 13 wants rollups updated "on events, plus a nightly rebuild". This recomputes
    /// instead, so the interval is what decides how stale a report can be: a minute means a
    /// finance reader is never looking at figures more than a minute behind, which is well inside
    /// what anybody reconciling a trading day needs.
    /// </remarks>
    [Range(10, 86_400)]
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// How many days back each pass rebuilds.
    /// </summary>
    /// <remarks>
    /// Three, not one. A refund or a void lands against the day the sale happened, not the day it
    /// was actioned, so yesterday's figures change today; rebuilding only the current day would
    /// leave those corrections invisible until the nightly pass. Three days covers a weekend's
    /// worth of late action without rewriting history on every pass.
    /// </remarks>
    [Range(1, 400)]
    public int LookbackDays { get; set; } = 3;

    /// <summary>
    /// How far back the nightly rebuild goes, in days.
    /// </summary>
    /// <remarks>
    /// The backstop spec section 13 asks for. It exists to repair anything the short pass missed —
    /// a long outage, a restored backup, a bug since fixed — which the incremental alternative
    /// could never do without someone noticing the drift first.
    /// </remarks>
    [Range(1, 1_000)]
    public int NightlyRebuildDays { get; set; } = 90;

    /// <summary>The venue-local hour the nightly rebuild runs at, 0 to 23.</summary>
    [Range(0, 23)]
    public int NightlyRebuildHourUtc { get; set; } = 3;
}
