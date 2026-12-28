using Microsoft.Extensions.DependencyInjection;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Creates service scopes that work on one shard. Background jobs run on these.</summary>
/// <param name="shard">The shard.</param>
/// <param name="services">Creates the underlying scopes.</param>
public sealed class ShardScope(Shard shard, IServiceScopeFactory services)
{
    /// <summary>The shard's name.</summary>
    public string Name => shard.Name;

    /// <summary>
    /// Whether this is the control database. Work that must happen once for the whole system runs in
    /// this one's pass.
    /// </summary>
    public bool IsControl => shard.IsControl;

    /// <summary>Creates a scope whose database is this shard.</summary>
    /// <returns>The scope. The caller disposes it.</returns>
    public AsyncServiceScope CreateAsyncScope()
    {
        var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ShardSession>().Use(shard);

        return scope;
    }
}
