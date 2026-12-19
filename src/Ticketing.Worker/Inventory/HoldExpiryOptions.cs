using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Inventory;

/// <summary>Settings for the hold expiry sweep (docs/design/phase1.md section 6).</summary>
public sealed class HoldExpiryOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "HoldExpiry";

    /// <summary>How often the sweep runs, in seconds.</summary>
    /// <remarks>
    /// Spec section 6 specifies 15 seconds. The upper bound is a minute because this is the
    /// longest a buyer waits to see abandoned units come back on sale, and a slot that looks sold
    /// out for minutes after it is not costs real sales.
    /// </remarks>
    [Range(1, 60)]
    public int IntervalSeconds { get; set; } = 15;

    /// <summary>Most holds expired per pass.</summary>
    /// <remarks>
    /// Spec section 6 specifies 500. Batching bounds how long the sweep holds locks: one
    /// unbounded UPDATE over a backlog would block every buyer contending for those pools.
    /// </remarks>
    [Range(1, 5_000)]
    public int BatchSize { get; set; } = 500;

    /// <summary>Most passes one tick may run before waiting for the next interval.</summary>
    /// <remarks>
    /// Lets a backlog drain faster than one batch per interval — after an outage there may be
    /// tens of thousands of lapsed holds, and 500 per 15 seconds would take hours. Bounded so a
    /// single tick cannot run indefinitely when holds lapse as fast as they are swept.
    /// </remarks>
    [Range(1, 100)]
    public int MaxPassesPerTick { get; set; } = 20;
}
