using System.Collections.Concurrent;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Ticketing.Application.Sharding.Planning;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Finds out how busy each shard is, and which sales will open on it.</summary>
/// <param name="options">How long load is measured over, and how it is estimated.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// It remembers the last minutes, so there has to be one for the whole process. After a restart the first
/// numbers are of a shorter time.
/// </remarks>
public sealed class ShardLoadReader(IOptions<PlannerOptions> options, TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<string, History> _histories = new(StringComparer.Ordinal);

    /// <summary>Reads one shard.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What each of its slices has and expects, those with nothing left out.</returns>
    public async Task<IReadOnlyDictionary<int, SliceLoad>> ReadAsync(
        Shard shard,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(shard);

        var now = timeProvider.GetUtcNow();
        await using var connection = new SqlConnection(shard.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var measured = await MeasureAsync(connection, shard.Name, now, cancellationToken).ConfigureAwait(false);
        var openings = (await connection.QueryAsync<Opening>(new CommandDefinition(
            """
            SELECT   dbo.SliceOf(p.Id) AS Slice, s.SalesOpenAt AS At,
                     MAX(p.ExpectedOrdersPerSecond) AS Expected, ISNULL(SUM(i.Capacity), 0) AS Capacity
            FROM     Slots s
                     INNER JOIN Products p ON p.Id = s.ProductId
                     OUTER APPLY (SELECT SUM(CAST(x.Capacity AS bigint)) AS Capacity
                                  FROM InventoryPools x WHERE x.SlotId = s.Id) i
            WHERE    p.Status = N'Published' AND s.Status = N'Scheduled'
              AND    s.SalesOpenAt > @From AND s.SalesOpenAt <= @Until
            GROUP BY p.Id, s.SalesOpenAt;
            """,
            new
            {
                From = now.AddMinutes(-Math.Max(options.Value.RushMinutes, options.Value.KeepStillMinutes)),
                Until = now.AddDays(options.Value.CarryDays),
            },
            commandTimeout: 60,
            cancellationToken: cancellationToken)).ConfigureAwait(false)).ToLookup(row => row.Slice);

        var planner = new ShardPlanner(options.Value);

        return measured.Keys.Union(openings.Select(group => group.Key)).ToDictionary(
            slice => slice,
            slice => new SliceLoad(
                measured.GetValueOrDefault(slice),
                [.. openings[slice].Select(row => new PlannedOpening(
                    row.At, row.Expected ?? planner.Estimate(row.Capacity)))]));
    }

    /// <summary>Counts new orders since the last time, and averages over the last minutes.</summary>
    private async Task<Dictionary<int, double>> MeasureAsync(
        SqlConnection connection,
        string shard,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var history = _histories.GetOrAdd(shard, _ => new History());

        // Change tracking already lists the new orders, so nothing else has to be indexed or scanned.
        var version = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT CHANGE_TRACKING_CURRENT_VERSION();",
            cancellationToken: cancellationToken)).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"'{shard}' does not record changes. Run 'EXEC dbo.StartChangeTracking' there.");

        if (history.Last is { } last)
        {
            var counts = await connection.QueryAsync<(int Slice, int Orders)>(new CommandDefinition(
                // An event that has just moved here brought old orders along. They cannot be told by their age:
                // on a shard with too much to do, new ones are old too by the time they are saved.
                """
                SELECT c.Id INTO #New
                FROM   CHANGETABLE(CHANGES dbo.Orders, @Since) c WHERE c.SYS_CHANGE_OPERATION = 'I'
                OPTION (MAXDOP 4);

                SELECT n.Slice, COUNT(*)
                FROM   (SELECT dbo.SliceOf(Id) AS Slice FROM #New) n
                WHERE  NOT EXISTS (
                           SELECT 1 FROM SliceOwnership o
                           WHERE  o.SliceId = n.Slice
                             AND  (o.State IN (N'Arriving', N'Moved') OR (o.Epoch > 1 AND o.ChangedAt >= @From)))
                GROUP BY n.Slice;
                """,
                new { Since = last.Version, From = last.At },
                commandTimeout: 60,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            history.Samples.Enqueue(new Sample(last.At, now, counts.ToDictionary(c => c.Slice, c => c.Orders)));
        }

        history.Last = (version, now);

        while (history.Samples.TryPeek(out var oldest)
            && now - oldest.From > TimeSpan.FromMinutes(options.Value.MeasureMinutes)
            && history.Samples.Count > 1)
        {
            history.Samples.Dequeue();
        }

        var seconds = history.Samples.Sum(sample => (sample.Until - sample.From).TotalSeconds);

        return history.Samples
            .SelectMany(sample => sample.Orders)
            .GroupBy(slice => slice.Key)
            .ToDictionary(slice => slice.Key, slice => slice.Sum(count => count.Value) / Math.Max(seconds, 1));
    }

    private sealed class History
    {
        public (long Version, DateTimeOffset At)? Last { get; set; }

        public Queue<Sample> Samples { get; } = new();
    }

    private sealed record Sample(DateTimeOffset From, DateTimeOffset Until, Dictionary<int, int> Orders);

    private sealed class Opening
    {
        public int Slice { get; init; }

        public DateTimeOffset At { get; init; }

        public int? Expected { get; init; }

        public long Capacity { get; init; }
    }
}
