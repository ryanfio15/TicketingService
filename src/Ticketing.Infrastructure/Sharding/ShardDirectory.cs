using System.Collections.Concurrent;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Ticketing.Domain.Common;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Says which shard each slice is on.</summary>
/// <param name="catalog">The configured shards.</param>
/// <param name="timeProvider">Clock, for when a slice was created.</param>
/// <remarks>
/// Answers are kept for the life of the process. That is safe only while slices never move; moving
/// one needs the ownership check of design section 4 first.
/// </remarks>
public sealed class ShardDirectory(ShardCatalog catalog, TimeProvider timeProvider)
{
    /// <summary>
    /// One statement, so two products created together still count each other's slice or tie, and a
    /// tie only costs balance.
    /// </summary>
    private const string PlaceSql = """
        INSERT INTO Slices (ShardName, CreatedAt)
        OUTPUT inserted.Id, inserted.ShardName
        SELECT TOP (1) s.value, @CreatedAt
        FROM   OPENJSON(@Shards) s
        ORDER BY (SELECT COUNT(*) FROM Slices x WHERE x.ShardName = s.value), CAST(s.[key] AS int);
        """;

    private readonly ConcurrentDictionary<int, Shard> _known = new();

    /// <summary>Finds the shard holding a slice.</summary>
    /// <param name="slice">The slice number.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The shard, or null when no such slice exists.</returns>
    public async Task<Shard?> FindAsync(int slice, CancellationToken cancellationToken)
    {
        if (slice == RoutedId.First || !catalog.IsSharded)
        {
            return catalog.Control;
        }

        if (_known.TryGetValue(slice, out var known))
        {
            return known;
        }

        await using var connection = new SqlConnection(catalog.Control.ConnectionString);

        var name = await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT ShardName FROM Slices WHERE Id = @Slice;",
            new { Slice = slice },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        return name is null ? null : _known.GetOrAdd(slice, catalog.Get(name));
    }

    /// <summary>Creates a slice on the shard that holds the fewest.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The slice number and where it was placed.</returns>
    public async Task<(int Slice, Shard Shard)> PlaceAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(catalog.Control.ConnectionString);

        var (slice, name) = await connection.QuerySingleAsync<(int, string)>(new CommandDefinition(
            PlaceSql,
            new
            {
                Shards = JsonSerializer.Serialize(catalog.All.Select(shard => shard.Name)),
                CreatedAt = timeProvider.GetUtcNow(),
            },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        return (slice, _known.GetOrAdd(slice, catalog.Get(name)));
    }
}
