using System.ComponentModel.DataAnnotations;

namespace Ticketing.Infrastructure.Inventory;

/// <summary>Settings for the availability cache (docs/design/phase1.md section 6).</summary>
public sealed class AvailabilityCacheOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "AvailabilityCache";

    /// <summary>How long a cached availability snapshot lives, in milliseconds.</summary>
    /// <remarks>
    /// Spec section 6 specifies 2 seconds. Expressed in milliseconds so it can be tuned below a
    /// second without changing the type, and bounded at 30 seconds because beyond that the
    /// displayed count stops being a useful approximation of reality on a slot that is selling.
    /// </remarks>
    [Range(100, 30_000)]
    public int TtlMilliseconds { get; set; } = 2_000;
}
