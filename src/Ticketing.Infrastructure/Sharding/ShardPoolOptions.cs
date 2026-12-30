using System.ComponentModel.DataAnnotations;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>How shards are created and reached that are not in the settings one by one (ADR 0025).</summary>
public sealed class ShardPoolOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "ShardPool";

    /// <summary>What stands for the shard's name in a connection string pattern.</summary>
    public const string NamePlaceholder = "{name}";

    /// <summary>
    /// The connection string of every such shard, with <see cref="NamePlaceholder"/> for its name. Without it
    /// the shards are exactly those in the settings.
    /// </summary>
    public string? ConnectionPattern { get; set; }

    /// <summary>
    /// The connection string that the API and the worker use, for a program whose own pattern has administrator
    /// rights. The login in it is created on each new shard, with the rights to sell and no more. Leave it out
    /// when they all use one login.
    /// </summary>
    public string? SellerPattern { get; set; }

    /// <summary>What a new shard's name begins with. A number follows.</summary>
    [RegularExpression("^[a-z][a-z0-9]{0,30}$")]
    public string NamePrefix { get; set; } = "pool";

    /// <summary>How many orders per second a new shard can carry.</summary>
    [Range(1, 100_000)]
    public int RatedOrdersPerSecond { get; set; } = 400;

    /// <summary>
    /// Size of a new database's log in MB, or 0 for SQL Server's own. A small one makes SQL Server write all changed
    /// pages every few seconds under load (ADR 0018).
    /// </summary>
    [Range(0, 1_000_000)]
    public int LogMegabytes { get; set; }
}
