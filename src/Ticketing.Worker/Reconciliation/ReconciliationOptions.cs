using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Reconciliation;

/// <summary>Settings for reconciliation (docs/design/phase1.md sections 12.7 and 13).</summary>
public sealed class ReconciliationOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "Reconciliation";

    /// <summary>
    /// How often the job wakes, in seconds.
    /// </summary>
    /// <remarks>
    /// This is the stuck-refund sweep's cadence, not the audit's. A buyer whose refund never
    /// reached the provider is waiting on money, so five minutes is the longest that should go
    /// unnoticed; the daily comparisons run only in the hour below.
    /// </remarks>
    [Range(30, 3_600)]
    public int IntervalSeconds { get; set; } = 300;

    /// <summary>The UTC hour the full daily comparison runs in, 0 to 23.</summary>
    /// <remarks>
    /// Early morning by default, when a provider's ledger for the previous day has settled and
    /// the database is quietest.
    /// </remarks>
    [Range(0, 23)]
    public int DailyRunHourUtc { get; set; } = 4;

    /// <summary>
    /// How many days back the daily comparison reconciles.
    /// </summary>
    /// <remarks>
    /// Two, not one, so a transaction near a day boundary is compared on both sides of it. The
    /// deduplicating fingerprint makes the overlap free: re-finding the same discrepancy updates
    /// one row rather than adding another.
    /// </remarks>
    [Range(1, 90)]
    public int WindowDays { get; set; } = 2;
}
