using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Catalog;

/// <summary>Settings for the slot cancellation job (docs/design/phase1.md section 11).</summary>
public sealed class SlotCancellationOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "SlotCancellation";

    /// <summary>How often the job looks for unfinished cancellations, in seconds.</summary>
    /// <remarks>
    /// Ten seconds. Cancelling a slot is rare, but when it happens somebody is watching the
    /// progress endpoint and buyers are waiting on their money, so an idle tick that costs one
    /// indexed query is worth paying for.
    /// </remarks>
    [Range(1, 3_600)]
    public int IntervalSeconds { get; set; } = 10;

    /// <summary>Admissions handled per batch.</summary>
    /// <remarks>
    /// Spec section 11 specifies 100. It is configurable so a deployment can trade throughput
    /// against transaction size, but the default is the number in the design.
    /// </remarks>
    [Range(1, 1_000)]
    public int BatchSize { get; set; } = 100;

    /// <summary>Most batches one tick may run before waiting for the next interval.</summary>
    /// <remarks>
    /// Bounded so one enormous cancellation cannot monopolise the worker: after this many batches
    /// the loop yields, and the other jobs — hold expiry above all — get their turn.
    /// </remarks>
    [Range(1, 100)]
    public int MaxBatchesPerTick { get; set; } = 10;
}
