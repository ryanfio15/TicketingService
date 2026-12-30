using System.Collections.Concurrent;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ticketing.Application.Sharding;
using Ticketing.Application.Sharding.Planning;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>
/// Adds, fills and empties shards by itself (docs/design/phase2-scale-out.md section 5, ADR 0026).
/// </summary>
/// <param name="catalog">The shards in use.</param>
/// <param name="lifecycle">Takes a shard from one state to the next.</param>
/// <param name="mover">Moves events.</param>
/// <param name="reader">Measures the load.</param>
/// <param name="options">The limits.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// Everything it needs is in the databases, so it can be stopped at any time and another one goes on. Only one
/// may run a pass at a time; the caller sees to that. The one thing it never does by itself is to allow
/// the deletion of a shard.
/// </remarks>
public sealed partial class ShardController(
    ShardCatalog catalog,
    ShardLifecycle lifecycle,
    SliceMover mover,
    ShardLoadReader reader,
    IOptions<PlannerOptions> options,
    TimeProvider timeProvider,
    ILogger<ShardController> logger)
{
    private readonly ShardPlanner _planner = new(options.Value);

    /// <summary>Looks at everything once, and does what is due apart from the moves themselves.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What was decided.</returns>
    public async Task<IReadOnlyList<ShardDecision>> RunPassAsync(CancellationToken cancellationToken)
    {
        await lifecycle.ListConfiguredAsync(cancellationToken).ConfigureAwait(false);
        await catalog.RefreshAsync(cancellationToken).ConfigureAwait(false);

        // First what an earlier pass began. One shard that fails does not hold up the others.
        foreach (var shard in await lifecycle.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            await TryAsync(shard.Name, () => ContinueAsync(shard, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }

        var (shards, events) = await LookAsync(cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        await RecordAsync(shards, events, now, cancellationToken).ConfigureAwait(false);

        var decisions = _planner.Decide(shards, events, now);

        foreach (var decision in decisions)
        {
            var what = (decision.Slice, decision.Shard) switch
            {
                ({ } slice, { } shard) => $"slice {slice} to {shard}",
                (_, { } shard) => shard,
                _ => "shards",
            };

            if (decision.Action == ShardAction.Warn)
            {
                Warned(logger, what, decision.Reason);
            }
            else
            {
                Decided(logger, decision.Action, what, decision.Reason);
            }

            await TryAsync(
                decision.Shard ?? "a new shard",
                () => CarryOutAsync(decision, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        return decisions;
    }

    /// <summary>Lists the moves that may run now.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Their numbers. Run each with <see cref="SliceMover.RunAsync"/>.</returns>
    /// <remarks>
    /// One that was begun is always among them: it may have stopped while buyers were waiting. Others wait
    /// until no sales open on either shard for a while.
    /// </remarks>
    public async Task<IReadOnlyList<int>> ListMovesAsync(CancellationToken cancellationToken)
    {
        var due = await mover.ListDueAsync(cancellationToken).ConfigureAwait(false);

        if (due.Count == 0)
        {
            return due;
        }

        var (_, events) = await LookAsync(cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        await using var control = new SqlConnection(catalog.Control.ConnectionString);
        var moves = await control.QueryAsync<(int Id, int Slice, string Source, string Target, string State)>(
            new CommandDefinition(
                "SELECT Id, SliceId, SourceShard, TargetShard, State FROM SliceMoves WHERE Id IN @Due;",
                new { Due = due },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        // The event itself counts as on the target, so both shards are looked at with it.
        return
        [
            .. moves
                .Where(move => move.State == nameof(SliceMoveState.Running)
                    || _planner.IsStill(events.Where(e => e.Shard == move.Source || e.Shard == move.Target), now))
                .Select(move => move.Id),
        ];
    }

    private async Task ContinueAsync(ShardStatus shard, CancellationToken cancellationToken)
    {
        switch (shard.State)
        {
            case ShardState.Provisioning:
                await lifecycle.ProvisionAsync(shard.Name, cancellationToken).ConfigureAwait(false);
                break;

            case ShardState.Draining:
                await lifecycle.ContinueDrainAsync(shard.Name, cancellationToken).ConfigureAwait(false);
                break;

            case ShardState.Empty:
                await lifecycle.ArchiveAsync(shard.Name, cancellationToken).ConfigureAwait(false);
                break;

            case ShardState.Archived when shard.RemovalApprovedBy is not null:
                await lifecycle.RemoveAsync(shard.Name, cancellationToken).ConfigureAwait(false);
                break;

            default:
                break;
        }
    }

    private async Task CarryOutAsync(ShardDecision decision, CancellationToken cancellationToken)
    {
        switch (decision.Action)
        {
            case ShardAction.Add:
                // The next pass creates it, and so does one after a crash.
                await lifecycle.AddAsync(cancellationToken).ConfigureAwait(false);
                break;

            case ShardAction.Activate:
                await lifecycle.ActivateAsync(decision.Shard!, cancellationToken).ConfigureAwait(false);
                break;

            case ShardAction.Resume:
                await lifecycle.ResumeAsync(decision.Shard!, cancellationToken).ConfigureAwait(false);
                break;

            case ShardAction.Drain:
                await lifecycle.DrainAsync(decision.Shard!, cancellationToken).ConfigureAwait(false);
                break;

            case ShardAction.Move:
                await mover
                    .RequestAsync(decision.Slice!.Value, decision.Shard!, decision.Reason, cancellationToken)
                    .ConfigureAwait(false);
                break;

            default:
                break;
        }
    }

    /// <summary>
    /// Collects what the planner has to know. Fails when one shard does not answer: a plan that leaves a shard
    /// out would be wrong.
    /// </summary>
    private async Task<(IReadOnlyList<PlannedShard> Shards, IReadOnlyList<PlannedEvent> Events)> LookAsync(
        CancellationToken cancellationToken)
    {
        await using var control = new SqlConnection(catalog.Control.ConnectionString);
        await using var rows = await control.QueryMultipleAsync(new CommandDefinition(
            """
            SELECT Name, State, RatedOrdersPerSecond, IsConfigured, QuietSince
            FROM   Shards WHERE State NOT IN (N'Archived', N'Removed') ORDER BY CreatedAt, Name;

            SELECT s.Id, s.ShardName, m.TargetShard, d.CompletedAt
            FROM   Slices s
                   LEFT JOIN SliceMoves m ON m.SliceId = s.Id AND m.CompletedAt IS NULL
                   OUTER APPLY (SELECT MAX(x.CompletedAt) AS CompletedAt FROM SliceMoves x
                                WHERE x.SliceId = s.Id AND x.State = N'Done') d;
            """,
            commandTimeout: 60,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var listed = (await rows.ReadAsync<Row>().ConfigureAwait(false)).AsList();
        var slices = (await rows.ReadAsync<(int Id, string Shard, string? Target, DateTimeOffset? MovedAt)>()
            .ConfigureAwait(false)).AsList();

        var loads = new ConcurrentDictionary<string, IReadOnlyDictionary<int, SliceLoad>>(StringComparer.Ordinal);
        await Task.WhenAll(catalog.All.Select(async shard =>
            loads[shard.Name] = await reader.ReadAsync(shard, cancellationToken).ConfigureAwait(false)))
            .ConfigureAwait(false);

        SliceLoad Find(string shard, int slice) =>
            loads.TryGetValue(shard, out var load) && load.TryGetValue(slice, out var found)
                ? found
                : new SliceLoad(0, []);

        var busy = slices.Where(slice => slice.Target is not null)
            .SelectMany(slice => new[] { slice.Shard, slice.Target! })
            .ToHashSet(StringComparer.Ordinal);

        // What belongs to no slice in the directory is from before there were shards.
        var first = loads.TryGetValue(ShardCatalog.ControlName, out var own) && own.TryGetValue(1, out var old)
            ? old
            : new SliceLoad(0, []);

        return (
            [
                .. listed.Select(shard => new PlannedShard(
                    shard.Name,
                    Enum.Parse<ShardState>(shard.State),
                    shard.RatedOrdersPerSecond,
                    !shard.IsConfigured,
                    shard.QuietSince,
                    busy.Contains(shard.Name))),
            ],
            [
                new PlannedEvent(1, ShardCatalog.ControlName, first.Openings, first.OrdersPerSecond),
                .. slices.Where(slice => slice.Id != 1).Select(slice =>
                {
                    var load = Find(slice.Shard, slice.Id);

                    return new PlannedEvent(
                        slice.Id,
                        slice.Target ?? slice.Shard,
                        load.Openings,
                        load.OrdersPerSecond,
                        slice.MovedAt,
                        slice.Target is not null);
                }),
            ]);
    }

    /// <summary>Notes what new events are placed by, and since when each shard has had little to do.</summary>
    private async Task RecordAsync(
        IReadOnlyList<PlannedShard> shards,
        IReadOnlyList<PlannedEvent> events,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var control = new SqlConnection(catalog.Control.ConnectionString);

        foreach (var shard in shards.Where(shard => shard.State == ShardState.Active))
        {
            var here = events.Where(e => e.Shard == shard.Name).ToList();
            var (peak, _) = _planner.FindPeak(here, now, TimeSpan.FromHours(options.Value.LookAheadHours));

            await control.ExecuteAsync(new CommandDefinition(
                """
                UPDATE Shards
                SET    PlannedOrdersPerSecond = @Planned,
                       QuietSince = CASE WHEN @IsQuiet = 1 THEN ISNULL(QuietSince, @Now) END
                WHERE  Name = @Name;
                """,
                new
                {
                    shard.Name,
                    Planned = (int)Math.Min(Math.Ceiling(peak), int.MaxValue),
                    IsQuiet = _planner.IsQuiet(shard, here, now),
                    Now = now,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        }
    }

    private async Task TryAsync(string shard, Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Tried again in the next pass.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            StepFailed(logger, shard, ex);
        }
    }

    [LoggerMessage(EventId = 1960, Level = LogLevel.Information,
        Message = "{Action} {What}: {Reason}")]
    private static partial void Decided(ILogger logger, ShardAction action, string what, string reason);

    [LoggerMessage(EventId = 1962, Level = LogLevel.Warning, Message = "Look at {What}: {Reason}")]
    private static partial void Warned(ILogger logger, string what, string reason);

    [LoggerMessage(EventId = 1961, Level = LogLevel.Error,
        Message = "Could not continue with {Shard}. Trying again in the next pass.")]
    private static partial void StepFailed(ILogger logger, string shard, Exception exception);

    private sealed class Row
    {
        public string Name { get; init; } = string.Empty;

        public string State { get; init; } = string.Empty;

        public int RatedOrdersPerSecond { get; init; }

        public bool IsConfigured { get; init; }

        public DateTimeOffset? QuietSince { get; init; }
    }
}
