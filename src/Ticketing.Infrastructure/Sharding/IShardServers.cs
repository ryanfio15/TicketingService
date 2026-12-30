namespace Ticketing.Infrastructure.Sharding;

/// <summary>Creates and deletes the databases themselves. Everything else about shards is the same everywhere.</summary>
/// <remarks>Every step can be repeated after it was stopped halfway.</remarks>
public interface IShardServers
{
    /// <summary>Creates an empty database, unless it exists.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the database can be connected to, false when its server is still starting.</returns>
    Task<bool> CreateAsync(Shard shard, CancellationToken cancellationToken);

    /// <summary>Makes a full backup, restores it beside the shard and compares the two.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="tables">The tables to compare.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Where the backup is.</returns>
    /// <exception cref="InvalidOperationException">The restored database differs.</exception>
    Task<string> BackUpAsync(Shard shard, IReadOnlyList<string> tables, CancellationToken cancellationToken);

    /// <summary>Deletes the database, unless it is gone. The backup stays.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when it is deleted.</returns>
    Task RemoveAsync(Shard shard, CancellationToken cancellationToken);
}
