using Microsoft.Extensions.DependencyInjection;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Every shard, as something a background job can run on.</summary>
/// <param name="catalog">The configured shards.</param>
/// <param name="services">Creates the scopes.</param>
public sealed class ShardScopes(ShardCatalog catalog, IServiceScopeFactory services)
{
    /// <summary>One entry per shard, the control database first.</summary>
    public IReadOnlyList<ShardScope> All { get; } =
        [.. catalog.All.Select(shard => new ShardScope(shard, services))];
}
