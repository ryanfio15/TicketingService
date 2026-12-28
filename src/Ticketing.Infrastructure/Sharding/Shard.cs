namespace Ticketing.Infrastructure.Sharding;

/// <summary>One database holding a share of the events.</summary>
/// <param name="Name">Its name in configuration and in the directory.</param>
/// <param name="ConnectionString">How to reach it.</param>
public sealed record Shard(string Name, string ConnectionString)
{
    /// <summary>Whether this is the control database, which is also the first shard.</summary>
    public bool IsControl => string.Equals(Name, ShardCatalog.ControlName, StringComparison.Ordinal);

    /// <summary>The name only. The connection string holds a password.</summary>
    /// <returns>The shard's name.</returns>
    public override string ToString() => Name;
}
