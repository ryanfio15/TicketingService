using System.ComponentModel.DataAnnotations;

namespace Ticketing.Application.Sharding.Planning;

/// <summary>When the controller adds and empties shards (docs/design/phase2-scale-out.md section 5).</summary>
public sealed class PlannerOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Controller";

    /// <summary>Seconds between two looks.</summary>
    [Range(1, 3_600)]
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>A shard is full at this percentage of what it can carry.</summary>
    [Range(10, 100)]
    public int FullPercent { get; set; } = 70;

    /// <summary>How far ahead shards are added.</summary>
    [Range(1, 168)]
    public int LookAheadHours { get; set; } = 24;

    /// <summary>How many shards are kept ready without events.</summary>
    [Range(0, 10)]
    public int SpareShards { get; set; } = 1;

    /// <summary>The most shards there may be, spare ones included. A mistake cannot create more.</summary>
    [Range(1, 1_000)]
    public int MaxShards { get; set; } = 8;

    /// <summary>The fewest active shards.</summary>
    [Range(1, 1_000)]
    public int MinShards { get; set; } = 1;

    /// <summary>A shard has little to do under this percentage of what it can carry.</summary>
    [Range(1, 90)]
    public int QuietPercent { get; set; } = 30;

    /// <summary>How long it must have had little to do before it is emptied.</summary>
    [Range(1, 10_080)]
    public int QuietMinutes { get; set; } = 1_440;

    /// <summary>A shard is only emptied when the others stay under this percentage without it.</summary>
    [Range(10, 100)]
    public int CarryPercent { get; set; } = 60;

    /// <summary>How far ahead that is checked.</summary>
    [Range(1, 60)]
    public int CarryDays { get; set; } = 7;

    /// <summary>No event moves this long before or after a sales opening on either of the two shards.</summary>
    [Range(0, 1_440)]
    public int KeepStillMinutes { get; set; } = 60;

    /// <summary>How long an event stays where it is after a move, so that none goes back and forth.</summary>
    [Range(0, 10_080)]
    public int MoveAgainAfterMinutes { get; set; } = 60;

    /// <summary>How long the rush after a sales opening is taken to last.</summary>
    [Range(1, 1_440)]
    public int RushMinutes { get; set; } = 60;

    /// <summary>Load is measured over this long.</summary>
    [Range(1, 60)]
    public int MeasureMinutes { get; set; } = 10;

    /// <summary>For events without an expected number of orders: how fast everything is taken to sell out.</summary>
    [Range(1, 1_440)]
    public int SellOutMinutes { get; set; } = 10;

    /// <summary>For the same events: how many tickets an order has.</summary>
    [Range(1, 100)]
    public int TicketsPerOrder { get; set; } = 2;
}
