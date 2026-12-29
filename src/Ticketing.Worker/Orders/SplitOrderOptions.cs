using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Orders;

/// <summary>Settings for finishing orders that span databases.</summary>
public sealed class SplitOrderOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "SplitOrders";

    /// <summary>How often to look for waiting orders, in seconds.</summary>
    [Range(1, 300)]
    public int IntervalSeconds { get; set; } = 2;

    /// <summary>Most orders to continue in one pass.</summary>
    [Range(1, 1_000)]
    public int BatchSize { get; set; } = 100;
}
