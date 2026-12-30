using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Ticketing.Application.Sharding;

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
/// With <c>ShardPool:ConnectionPattern</c>, shards can also come and go while the system runs (ADR 0025). The
/// control database lists them, and <see cref="ShardListRefresher"/> keeps this process's list up to date.
/// </para>
/// <para>
/// Read on first use rather than at registration, because a test host adds its configuration after
/// the services are registered.
/// </para>
/// </remarks>
public sealed partial class ShardCatalog(IConfiguration configuration)
{
    /// <summary>Name of the control database, and configuration section of the others.</summary>
    public const string ControlName = "control";

    /// <summary>Configuration section listing the shards beyond the first.</summary>
    public const string SectionName = "Shards";

    /// <summary>Name of the reporting database's connection string.</summary>
    public const string ReportingName = "Reporting";

    private readonly Lazy<IReadOnlyList<Shard>> _shards = new(() => Read(configuration));

    private readonly Lazy<Shard?> _reporting = new(() => ReadReporting(configuration));

    private readonly Lazy<string?> _pattern = new(() => ReadPattern(configuration));

    private volatile IReadOnlyList<Shard>? _current;

    private volatile TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Every shard in use, the control database first. It can change from one look to the next.</summary>
    public IReadOnlyList<Shard> All => _current ?? _shards.Value;

    /// <summary>The shards that the settings list one by one, the control database first.</summary>
    public IReadOnlyList<Shard> Configured => _shards.Value;

    /// <summary>Whether shards can come and go while the system runs.</summary>
    public bool HasPool => _pattern.Value is not null;

    /// <summary>The control database.</summary>
    public Shard Control => _shards.Value[0];

    /// <summary>Whether there is more than one database, or can be.</summary>
    public bool IsSharded => HasPool || All.Count > 1;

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

    /// <summary>Finds a shard, and reads the list again if this process has not heard of it.</summary>
    /// <param name="name">The shard's name.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The shard.</returns>
    /// <exception cref="InvalidOperationException">It is not in use.</exception>
    public async Task<Shard> GetAsync(string name, CancellationToken cancellationToken)
    {
        if (HasPool && All.All(shard => shard.Name != name))
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }

        return Get(name);
    }

    /// <summary>Reads from the control database which shards are in use.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when <see cref="All"/> is up to date.</returns>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (!HasPool)
        {
            return;
        }

        await using var control = new SqlConnection(Control.ConnectionString);

        var listed = (await control.QueryAsync<(string Name, string State)>(new CommandDefinition(
            "SELECT Name, State FROM Shards ORDER BY CreatedAt, Name;",
            cancellationToken: cancellationToken)).ConfigureAwait(false)).AsList();

        var unused = listed
            .Where(row => Enum.Parse<ShardState>(row.State)
                is ShardState.Provisioning or ShardState.Archived or ShardState.Removed)
            .Select(row => row.Name)
            .ToHashSet(StringComparer.Ordinal);

        List<Shard> now =
        [
            .. Configured.Where(shard => shard.IsControl || !unused.Contains(shard.Name)),
            .. listed
                .Where(row => !unused.Contains(row.Name) && Configured.All(shard => shard.Name != row.Name))
                .Select(row => Describe(row.Name)),
        ];

        if (now.SequenceEqual(All))
        {
            return;
        }

        _current = now;
        Interlocked.Exchange(
            ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .SetResult();
    }

    /// <summary>Waits until <see cref="All"/> changes after this call.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task that completes with the next change.</returns>
    public Task WaitForChangeAsync(CancellationToken cancellationToken) =>
        _changed.Task.WaitAsync(cancellationToken);

    /// <summary>Works out how to reach a shard, whether or not it is in use yet.</summary>
    /// <param name="name">The shard's name.</param>
    /// <returns>The shard.</returns>
    internal Shard Describe(string name)
    {
        if (Configured.FirstOrDefault(shard => shard.Name == name) is { } configured)
        {
            return configured;
        }

        // The name becomes part of a connection string.
        return NamePattern().IsMatch(name) && _pattern.Value is { } pattern
            ? new Shard(name, pattern.Replace(ShardPoolOptions.NamePlaceholder, name, StringComparison.Ordinal))
            : throw new InvalidOperationException($"'{name}' is not the name of a shard this process can reach.");
    }

    [GeneratedRegex("^[a-z][a-z0-9]{0,63}$")]
    private static partial Regex NamePattern();

    private static string? ReadPattern(IConfiguration configuration)
    {
        var pattern = configuration[
            $"{ShardPoolOptions.SectionName}:{nameof(ShardPoolOptions.ConnectionPattern)}"];

        return string.IsNullOrWhiteSpace(pattern) ? null
            : pattern.Contains(ShardPoolOptions.NamePlaceholder, StringComparison.Ordinal) ? pattern
            : throw new InvalidOperationException(
                $"'{ShardPoolOptions.SectionName}:{nameof(ShardPoolOptions.ConnectionPattern)}' does not "
                + $"contain '{ShardPoolOptions.NamePlaceholder}', so every shard would be the same database.");
    }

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

        if (reporting is null && (shards.Count > 1 || ReadPattern(configuration) is not null))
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
