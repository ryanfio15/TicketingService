using Microsoft.Data.SqlClient;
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
/// <c>ConnectionStrings:Reporting</c> is the reporting database, which lists and reports read (ADR 0021).
/// It is not a shard. It is required with more than one database and optional with one.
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

    /// <summary>Name of the reporting database's connection string.</summary>
    public const string ReportingName = "Reporting";

    private readonly Lazy<IReadOnlyList<Shard>> _shards = new(() => Read(configuration));

    private readonly Lazy<Shard?> _reporting = new(() => ReadReporting(configuration));

    /// <summary>Every shard, the control database first.</summary>
    public IReadOnlyList<Shard> All => _shards.Value;

    /// <summary>The control database.</summary>
    public Shard Control => All[0];

    /// <summary>Whether there is more than one database.</summary>
    public bool IsSharded => All.Count > 1;

    /// <summary>Whether lists and reports have a database of their own.</summary>
    public bool HasReportingDatabase => _reporting.Value is not null;

    /// <summary>The database lists and reports read: the only one there is, if they have none.</summary>
    public Shard Reporting => _reporting.Value ?? Control;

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

        var reporting = ReadReporting(configuration);

        if (reporting is null && shards.Count > 1)
        {
            throw new InvalidOperationException(
                $"Connection string '{ReportingName}' is not configured. Lists and reports need it when "
                + "there is more than one database.");
        }

        // Copying a database into itself, or one shard's orders into another, would sell and scan copies.
        if (reporting is not null && shards.Any(shard => IsSameDatabase(shard, reporting)))
        {
            throw new InvalidOperationException(
                $"Connection string '{ReportingName}' names a database that also sells.");
        }

        return shards;
    }

    private static Shard? ReadReporting(IConfiguration configuration) =>
        configuration.GetConnectionString(ReportingName) is { } connectionString
            && !string.IsNullOrWhiteSpace(connectionString)
                ? new Shard(ReportingName, connectionString)
                : null;

    private static bool IsSameDatabase(Shard shard, Shard other)
    {
        var (first, second) = (
            new SqlConnectionStringBuilder(shard.ConnectionString),
            new SqlConnectionStringBuilder(other.ConnectionString));

        return string.Equals(first.DataSource, second.DataSource, StringComparison.OrdinalIgnoreCase)
            && string.Equals(first.InitialCatalog, second.InitialCatalog, StringComparison.OrdinalIgnoreCase);
    }
}
