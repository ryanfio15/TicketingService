using System.ComponentModel.DataAnnotations;

namespace Ticketing.Application.Sharding;

/// <summary>
/// How the load on each database is measured and estimated, for the figures an operator decides from
/// (docs/design/phase2-scale-out.md section 5, [ADR 0028](../../../docs/design/adr/0028-shards-are-controlled-by-a-person.md)).
/// </summary>
/// <remarks>
/// Nothing here decides anything. Until ADR 0028 these settings also drove a program that added and emptied
/// databases by itself; now they only shape what <c>GET /api/v1/admin/shards</c> reports.
/// </remarks>
public sealed class ShardLoadOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "ShardLoad";

    /// <summary>Load is measured over this long.</summary>
    [Range(1, 60)]
    public int MeasureMinutes { get; set; } = 10;

    /// <summary>How long the rush after a sales opening is taken to last.</summary>
    [Range(1, 1_440)]
    public int RushMinutes { get; set; } = 60;

    /// <summary>How far ahead the sales openings that are coming are reported.</summary>
    [Range(1, 60)]
    public int CarryDays { get; set; } = 7;

    /// <summary>For events without an expected number of orders: how fast everything is taken to sell out.</summary>
    [Range(1, 1_440)]
    public int SellOutMinutes { get; set; } = 10;

    /// <summary>For the same events: how many tickets an order has.</summary>
    [Range(1, 100)]
    public int TicketsPerOrder { get; set; } = 2;

    /// <summary>Estimates the rush for an event from its stock, when it does not say what to expect.</summary>
    /// <param name="capacity">How many tickets go on sale together.</param>
    /// <returns>Orders per second.</returns>
    public double Estimate(long capacity) =>
        capacity / (double)TicketsPerOrder / (SellOutMinutes * 60);
}
