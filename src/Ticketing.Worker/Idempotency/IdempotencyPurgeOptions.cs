using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Idempotency;

/// <summary>Settings for the idempotency purge (docs/design/phase1.md section 13).</summary>
public sealed class IdempotencyPurgeOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "IdempotencyPurge";

    /// <summary>How often the purge runs, in seconds.</summary>
    /// <remarks>
    /// Every minute rather than every hour, so that deleting keeps pace with sales instead of coming in
    /// one burst. With the limits below, one database can lose 200,000 records a minute; 350 orders a
    /// second make 63,000.
    /// </remarks>
    [Range(30, 86_400)]
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>How long a completed record is kept so a late retry still replays.</summary>
    /// <remarks>Spec section 13 specifies 24 hours.</remarks>
    [Range(1, 168)]
    public int CompletedRetentionHours { get; set; } = 24;

    /// <summary>
    /// How long an in-progress record is kept before it is assumed to belong to a dead request.
    /// </summary>
    /// <remarks>
    /// Must comfortably exceed the longest a checkout can legitimately take, or a slow request
    /// would have its own key purged from under it and a concurrent retry could proceed in
    /// parallel. Fifteen minutes is well beyond any request this API makes, including the payment
    /// intent round trip.
    /// </remarks>
    [Range(1, 1_440)]
    public int InProgressRetentionMinutes { get; set; } = 15;

    /// <summary>Most records deleted per pass.</summary>
    /// <remarks>Well below 5,000, where SQL Server may lock the whole table.</remarks>
    [Range(1, 10_000)]
    public int BatchSize { get; set; } = 1_000;

    /// <summary>Most passes one tick may run.</summary>
    [Range(1, 1_000)]
    public int MaxPassesPerTick { get; set; } = 200;
}
