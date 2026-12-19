using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Orders;

/// <summary>Settings for the order reconciler (docs/design/phase1.md section 9).</summary>
public sealed class OrderReconcilerOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "OrderReconciler";

    /// <summary>How often the reconciler runs, in seconds.</summary>
    [Range(10, 3_600)]
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// How long an order may sit pending payment before the provider is asked about it.
    /// </summary>
    /// <remarks>
    /// Spec section 9 specifies ten minutes. It must stay comfortably longer than a buyer takes to
    /// finish paying, or the reconciler would be interrogating the provider about people who are
    /// still typing their card number — and would expire an order a moment before its webhook
    /// arrived.
    /// </remarks>
    [Range(1, 1_440)]
    public int PendingGraceMinutes { get; set; } = 10;

    /// <summary>Most orders examined per pass.</summary>
    /// <remarks>
    /// Each one is a call to the provider, so this is rate-limited by politeness as much as by
    /// load: a backlog should drain over several passes rather than in one burst of requests.
    /// </remarks>
    [Range(1, 500)]
    public int BatchSize { get; set; } = 50;
}
