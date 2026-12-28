namespace Ticketing.Infrastructure.Sharding;

/// <summary>Which database the current scope is working on.</summary>
/// <param name="catalog">The configured shards.</param>
/// <remarks>
/// One per request or job pass. It starts on the control database, because checking who the caller is
/// comes before knowing what they want. Move it through <see cref="ShardRouter"/>, which refuses to
/// leave unsaved changes behind.
/// </remarks>
public sealed class ShardSession(ShardCatalog catalog)
{
    private Shard? _current;

    /// <summary>The database in use.</summary>
    public Shard Current => _current ?? catalog.Control;

    /// <summary>Switches database. The next connection opened goes there.</summary>
    /// <param name="shard">The shard to use.</param>
    public void Use(Shard shard) => _current = shard;
}
