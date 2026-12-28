using Microsoft.Extensions.Configuration;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>
/// The databases this process knows about.
/// </summary>
/// <param name="configuration">Application configuration.</param>
/// <remarks>
/// <para>
/// <c>ConnectionStrings:Ticketing</c> is the control database, which is also the first shard. Each
/// further shard is one entry under <c>Shards</c>, its name mapped to its connection string. With
/// none, the system runs on one database.
/// </para>
/// <para>
/// Read on first use rather than at registration, because a test host adds its configuration after
/// the services are registered.
/// </para>
/// </remarks>
public sealed class ShardCatalog(IConfiguration configuration)
{
    /// <summary>Name of the control database, and configuration section of the others.</summary>
    public const string ControlName = "control";

    /// <summary>Configuration section listing the shards beyond the first.</summary>
    public const string SectionName = "Shards";

    private readonly Lazy<IReadOnlyList<Shard>> _shards = new(() => Read(configuration));

    /// <summary>Every shard, the control database first.</summary>
    public IReadOnlyList<Shard> All => _shards.Value;

    /// <summary>The control database.</summary>
    public Shard Control => All[0];

    /// <summary>Whether there is more than one database.</summary>
    public bool IsSharded => All.Count > 1;

    /// <summary>Finds a shard by the name the directory recorded.</summary>
    /// <param name="name">The shard's name.</param>
    /// <returns>The shard.</returns>
    /// <exception cref="InvalidOperationException">
    /// The directory names a shard this process has no connection string for. Guessing another one
    /// would report the event as missing or sell it twice.
    /// </exception>
    public Shard Get(string name) =>
        All.FirstOrDefault(shard => string.Equals(shard.Name, name, StringComparison.Ordinal))
        ?? throw new InvalidOperationException(
            $"Shard '{name}' is in the directory but not in the '{SectionName}' configuration.");

    private static List<Shard> Read(IConfiguration configuration)
    {
        var control = configuration.GetConnectionString("Ticketing")
            ?? throw new InvalidOperationException("Connection string 'Ticketing' is not configured.");

        var shards = new List<Shard> { new(ControlName, control) };

        foreach (var entry in configuration.GetSection(SectionName).GetChildren()
            .OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(entry.Value))
            {
                throw new InvalidOperationException(
                    $"'{SectionName}:{entry.Key}' has no connection string.");
            }

            if (string.Equals(entry.Key, ControlName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"'{SectionName}:{entry.Key}' reuses the name of the control database.");
            }

            shards.Add(new Shard(entry.Key, entry.Value));
        }

        return shards;
    }
}
