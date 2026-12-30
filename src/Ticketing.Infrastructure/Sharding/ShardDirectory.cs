using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Ticketing.Domain.Common;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Knows which shard holds each slice (docs/design/phase2-scale-out.md section 4).</summary>
/// <param name="catalog">The configured shards.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// The list is in the control database. Each process remembers the answers, so that database can be down
/// without stopping sales. A slice can move, so a remembered answer is confirmed with the shard itself a
/// few times a second, once for everybody who is asking.
/// </remarks>
public sealed class ShardDirectory(ShardCatalog catalog, TimeProvider timeProvider)
{
    /// <summary>
    /// How long a shard's confirmation is good for. A move gives the requests that are running longer than
    /// this to finish.
    /// </summary>
    internal static readonly TimeSpan ConfirmedFor = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a request waits for a move before it is refused.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan BetweenLooks = TimeSpan.FromMilliseconds(50);

    // Picks the shard with the most room in the next day, in steps of a tenth, and among equals the one with the
    // fewest slices. Nobody knows yet when this event goes on sale: when it is published, the controller may move
    // it. Two events created at the same moment may land together, which only makes the balance slightly less even.
    private const string PlaceSql = """
        INSERT INTO Slices (ShardName, CreatedAt)
        OUTPUT inserted.Id, inserted.ShardName
        SELECT TOP (1) s.value, @CreatedAt
        FROM   OPENJSON(@Shards) s
        WHERE  NOT EXISTS (
                   -- Locked, so that a shard cannot stop taking events while one is being placed on it.
                   SELECT 1 FROM Shards x WITH (HOLDLOCK) WHERE x.Name = s.value AND x.State <> N'Active')
        ORDER BY (SELECT ISNULL(MAX(10 * x.PlannedOrdersPerSecond / NULLIF(x.RatedOrdersPerSecond, 0)), 0)
                  FROM Shards x WHERE x.Name = s.value),
                 (SELECT COUNT(*) FROM Slices x WHERE x.ShardName = s.value), CAST(s.[key] AS int);
        """;

    private readonly ConcurrentDictionary<int, Known> _known = new();

    private readonly ConcurrentDictionary<int, Lazy<Task<Shard?>>> _looking = new();

    private readonly ConcurrentDictionary<(int Slice, string Shard), (bool IsHere, long At)> _here = new();

    /// <summary>
    /// Finds the shard that may sell a slice, and waits while the slice is moving.
    /// </summary>
    /// <param name="slice">The slice number.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The shard, or <see langword="null"/> when no such slice was ever created.</returns>
    /// <exception cref="SliceMovingException">The move is taking too long.</exception>
    public async Task<Shard?> FindOwnerAsync(int slice, CancellationToken cancellationToken)
    {
        if (slice == RoutedId.First || !catalog.IsSharded)
        {
            return catalog.Control;
        }

        if (_known.TryGetValue(slice, out var known) && !HasPassed(ConfirmedFor, known.ConfirmedAt))
        {
            return known.Shard;
        }

        // Not cancelled with the request that happens to be first: others wait for the same answer.
        return await _looking
            .GetOrAdd(slice, number => new Lazy<Task<Shard?>>(() => ConfirmAsync(number)))
            .Value
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Whether a shard has a slice, asking only that shard.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="slice">The slice number.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when its rows are there. They cannot be written while the slice is frozen.</returns>
    public async Task<bool> IsOnAsync(Shard shard, int slice, CancellationToken cancellationToken)
    {
        if (slice == RoutedId.First || !catalog.IsSharded)
        {
            return shard.IsControl;
        }

        if (_here.TryGetValue((slice, shard.Name), out var last) && !HasPassed(ConfirmedFor, last.At))
        {
            return last.IsHere;
        }

        await using var connection = new SqlConnection(shard.ConnectionString);

        var state = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT State FROM SliceOwnership WHERE SliceId = @Slice;",
            new { Slice = slice },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var isHere = state is nameof(SliceState.Owned) or nameof(SliceState.Closing) or nameof(SliceState.Frozen);

        // As with the directory, made-up slices are not remembered.
        if (state is not null || _known.ContainsKey(slice))
        {
            _here[(slice, shard.Name)] = (isHere, Now());
        }

        return isHere;
    }

    /// <summary>Creates a slice for a new event on the shard with the fewest.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The slice and its shard.</returns>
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

        var shard = await catalog.GetAsync(name, cancellationToken).ConfigureAwait(false);

        // If this fails, a number is used up and the event is not created.
        await using var owner = new SqlConnection(shard.ConnectionString);
        await owner.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO SliceOwnership (SliceId, State, Epoch, ChangedAt) VALUES (@Slice, N'Owned', 1, @At);
            """,
            new { Slice = slice, At = timeProvider.GetUtcNow() },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        Confirm(slice, shard);

        return (slice, shard);
    }

    private async Task<Shard?> ConfirmAsync(int slice)
    {
        try
        {
            var startedAt = Now();
            var shard = _known.TryGetValue(slice, out var known)
                ? known.Shard
                : await ReadAsync(slice, CancellationToken.None).ConfigureAwait(false);

            while (shard is not null)
            {
                var (isReachable, state) = await ReadStateAsync(shard, slice).ConfigureAwait(false);

                if (state == SliceState.Owned)
                {
                    Confirm(slice, shard);

                    return shard;
                }

                // A shard that is down says so itself when it is used, and some work goes on without it.
                if (!isReachable)
                {
                    return shard;
                }

                var current = await ReadAsync(slice, CancellationToken.None).ConfigureAwait(false);

                // It never heard of the slice and yet it is the right place: there is nothing to find.
                if (state is null && current == shard)
                {
                    return shard;
                }

                if (HasPassed(LongestWait, startedAt))
                {
                    throw new SliceMovingException();
                }

                if (current == shard)
                {
                    await Task.Delay(BetweenLooks).ConfigureAwait(false);
                }

                shard = current;
            }

            return null;
        }
        finally
        {
            _looking.TryRemove(slice, out _);
        }
    }

    private async Task<Shard?> ReadAsync(int slice, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(catalog.Control.ConnectionString);

        var name = await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT ShardName FROM Slices WHERE Id = @Slice;",
            new { Slice = slice },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        // An id nobody issued is not remembered: made-up ids would fill the memory.
        if (name is null)
        {
            return null;
        }

        var shard = await catalog.GetAsync(name, cancellationToken).ConfigureAwait(false);
        _known[slice] = new Known(shard, null);

        return shard;
    }

    private static async Task<(bool IsReachable, SliceState? State)> ReadStateAsync(Shard shard, int slice)
    {
        await using var connection = new SqlConnection(shard.ConnectionString);

        try
        {
            await connection.OpenAsync().ConfigureAwait(false);

            var state = await connection
                .QuerySingleOrDefaultAsync<string?>(
                    "SELECT State FROM SliceOwnership WHERE SliceId = @Slice;", new { Slice = slice })
                .ConfigureAwait(false);

            return (true, state is null ? null : Enum.Parse<SliceState>(state));
        }
        catch (SqlException) when (connection.State != ConnectionState.Open)
        {
            return (false, null);
        }
    }

    private void Confirm(int slice, Shard shard) => _known[slice] = new Known(shard, Now());

    // Real time, not the injected clock: this is about how fast other processes find out, and a test that
    // stops the clock must not stop that.
    private static long Now() => TimeProvider.System.GetTimestamp();

    private static bool HasPassed(TimeSpan time, long? since) =>
        since is not { } at || TimeProvider.System.GetElapsedTime(at) > time;

    private sealed record Known(Shard Shard, long? ConfirmedAt);
}
