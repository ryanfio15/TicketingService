using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ticketing.Domain.Common;
using Ticketing.Domain.Idempotency;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Reporting;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Moves a slice to another shard while it sells (design section 5, ADR 0024).</summary>
/// <param name="catalog">The configured shards.</param>
/// <param name="context">Only for its model, which lists the tables.</param>
/// <param name="options">Limits.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// The rows are copied while sales go on, then what changed meanwhile, until little is left. Only then do
/// buyers wait: running requests finish, the slice is frozen, the last changes are copied, both copies are
/// compared, and the target takes over.
/// </para>
/// <para>
/// The source gives the slice up before the target gets it. Until then any failure leaves the slice where it
/// was; after that the move can only be completed. A process that stops half-way leaves a row that the next
/// call reads, and the source's own record says which of the two it is.
/// </para>
/// </remarks>
public sealed partial class SliceMover(
    ShardCatalog catalog,
    TicketingDbContext context,
    IOptions<SliceMoverOptions> options,
    TimeProvider timeProvider,
    ILogger<SliceMover> logger)
{
    /// <summary>Small enough that SQL Server does not lock the whole table, which others sell from.</summary>
    private const int BatchSize = 2_000;

    private const int MaxCatchUps = 50;

    /// <summary>Longer than an insert can take before it is given up, in seconds.</summary>
    private const int LongestInsert = 60;

    /// <summary>Leaves the other processors to those who are selling.</summary>
    private const string FewProcessors = "OPTION (MAXDOP 4);";

    private static readonly TimeSpan BetweenAttempts = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Makes the hidden rows of the slice visible to this transaction only. Nobody else sees the change,
    /// because it is taken back before the commit. It also fails when another process has changed the state.
    /// </summary>
    private const string ShowHidden = """
        UPDATE dbo.SliceOwnership SET State = N'Owned' WHERE SliceId = @Slice AND State = @Hidden;

        IF @@ROWCOUNT <> 1
            THROW 51002, N'The slice is not in the state this move left it in.', 1;
        """;

    private const string HideAgain =
        "UPDATE dbo.SliceOwnership SET State = @Hidden WHERE SliceId = @Slice AND State = N'Owned';";

    private readonly IReadOnlyList<SliceTable> _tables = SliceTable.ListAll(context.Model);

    /// <summary>Set by tests: stops as if the process had been killed when it returns true.</summary>
    internal Func<SliceMoveStep, bool>? IsKilledAt { get; set; }

    /// <summary>Asks for a slice to be moved.</summary>
    /// <param name="slice">The slice. The first one cannot move.</param>
    /// <param name="targetShard">Name of the shard it should go to.</param>
    /// <param name="reason">Why, for the record.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The number of the move, or <see langword="null"/> when the slice is already there, is already moving, or
    /// does not exist, or when the shard takes no events.
    /// </returns>
    public async Task<int?> RequestAsync(
        int slice,
        string targetShard,
        string reason,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(slice, RoutedId.First);
        await catalog.GetAsync(targetShard, cancellationToken).ConfigureAwait(false);

        await using var control = new SqlConnection(catalog.Control.ConnectionString);

        return await control.QuerySingleOrDefaultAsync<int?>(new CommandDefinition(
            """
            INSERT INTO SliceMoves
                (SliceId, SourceShard, TargetShard, State, Reason, AttemptCount, RequestedAt, NextAttemptAt)
            OUTPUT inserted.Id
            SELECT s.Id, s.ShardName, @Target, N'Requested', @Reason, 0, @Now, @Now
            FROM   Slices s WITH (UPDLOCK, HOLDLOCK)
            WHERE  s.Id = @Slice
              AND  s.ShardName <> @Target
              AND  NOT EXISTS (
                       SELECT 1 FROM Shards x WITH (HOLDLOCK) WHERE x.Name = @Target AND x.State <> N'Active')
              AND  NOT EXISTS (SELECT 1 FROM SliceMoves m WHERE m.SliceId = s.Id AND m.CompletedAt IS NULL);
            """,
            new { Slice = slice, Target = targetShard, Reason = reason, Now = timeProvider.GetUtcNow() },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Lists the moves that can be worked on now, unfinished ones first.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Their numbers.</returns>
    public async Task<IReadOnlyList<int>> ListDueAsync(CancellationToken cancellationToken)
    {
        await using var control = new SqlConnection(catalog.Control.ConnectionString);

        return [.. await control.QueryAsync<int>(new CommandDefinition(
            """
            SELECT Id FROM SliceMoves
            WHERE  CompletedAt IS NULL AND (State = N'Running' OR NextAttemptAt <= @Now)
            ORDER BY CASE WHEN State = N'Running' THEN 0 ELSE 1 END, Id;
            """,
            new { Now = timeProvider.GetUtcNow() },
            cancellationToken: cancellationToken)).ConfigureAwait(false)];
    }

    /// <summary>Carries out a move, or finishes or undoes what a stopped process left of it.</summary>
    /// <param name="moveId">The number of the move.</param>
    /// <param name="cancellationToken">Cancels the operation, which undoes it if it still can be.</param>
    /// <returns>
    /// What became of it. <see cref="SliceMoveState.Requested"/> means later: another move is using one of the
    /// shards, or this attempt failed.
    /// </returns>
    public async Task<SliceMoveState> RunAsync(int moveId, CancellationToken cancellationToken)
    {
        // Not pooled: closing it ends the session and so gives the locks back.
        await using var control = await OpenAsync(catalog.Control, isPooled: false, cancellationToken)
            .ConfigureAwait(false);

        var move = await control.QuerySingleAsync<Work>(new CommandDefinition(
            """
            SELECT Id, SliceId, SourceShard, TargetShard, State, AttemptCount, ArrivalVersion
            FROM   SliceMoves WHERE Id = @Id;
            """,
            new { Id = moveId },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (move.State is SliceMoveState.Done or SliceMoveState.Cancelled)
        {
            return move.State;
        }

        // One move per shard at a time, in a fixed order so that two movers cannot wait for each other.
        foreach (var shard in new[] { move.SourceShard, move.TargetShard }.Order(StringComparer.Ordinal))
        {
            if (!await TryLockAsync(control, $"ticketing-slice-move:{shard}", TimeSpan.Zero, cancellationToken)
                .ConfigureAwait(false))
            {
                return SliceMoveState.Requested;
            }
        }

        var source = await catalog.GetAsync(move.SourceShard, cancellationToken).ConfigureAwait(false);
        var target = await catalog.GetAsync(move.TargetShard, cancellationToken).ConfigureAwait(false);

        var (state, epoch) = await ReadOwnershipAsync(source, move.SliceId, cancellationToken)
            .ConfigureAwait(false);

        if (state != SliceState.Moved)
        {
            var failure = await TryMoveAsync(control, move, source, target, epoch, cancellationToken)
                .ConfigureAwait(false);

            // Asked again rather than remembered: a commit can succeed although its answer was lost.
            (state, _) = await ReadOwnershipAsync(source, move.SliceId, CancellationToken.None)
                .ConfigureAwait(false);

            if (state != SliceState.Moved)
            {
                return await UndoAsync(control, move, source, target, failure).ConfigureAwait(false);
            }
        }

        await CompleteAsync(control, move, target).ConfigureAwait(false);

        return SliceMoveState.Done;
    }

    /// <summary>Deletes what moves left behind long enough ago.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many slices were cleaned up.</returns>
    public async Task<int> DeleteOldCopiesAsync(CancellationToken cancellationToken)
    {
        var before = timeProvider.GetUtcNow().AddDays(-options.Value.KeepOldCopyDays);
        var deleted = 0;

        foreach (var shard in catalog.All)
        {
            await using var control = await OpenAsync(catalog.Control, isPooled: false, cancellationToken)
                .ConfigureAwait(false);

            // A slice that comes back starts by deleting the old copy too.
            if (!await TryLockAsync(
                control, $"ticketing-slice-move:{shard.Name}", TimeSpan.Zero, cancellationToken)
                .ConfigureAwait(false))
            {
                continue;
            }

            await using var connection = await OpenAsync(shard, isPooled: true, cancellationToken)
                .ConfigureAwait(false);

            var old = await connection.QueryAsync<(int Slice, long Epoch)>(new CommandDefinition(
                "SELECT SliceId, Epoch FROM SliceOwnership WHERE State = N'Moved' AND ChangedAt < @Before;",
                new { Before = before },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            foreach (var (slice, epoch) in old)
            {
                // The rows are the only copy unless another shard says it has the slice now.
                if (!await IsSoldElsewhereAsync(control, shard, slice, epoch, cancellationToken)
                    .ConfigureAwait(false))
                {
                    OldCopyNeeded(logger, slice, shard.Name);

                    continue;
                }

                await DeleteRowsAsync(connection, slice, SliceState.Moved, cancellationToken)
                    .ConfigureAwait(false);
                await connection.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM SliceOwnership WHERE SliceId = @Slice AND State = N'Moved';",
                    new { Slice = slice },
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

                OldCopyDeleted(logger, slice, shard.Name);
                deleted++;
            }
        }

        return deleted;
    }

    private async Task<bool> IsSoldElsewhereAsync(
        SqlConnection control,
        Shard shard,
        int slice,
        long epoch,
        CancellationToken cancellationToken)
    {
        var owner = await control.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT ShardName FROM Slices WHERE Id = @Slice;",
            new { Slice = slice },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (owner is null || owner == shard.Name)
        {
            return false;
        }

        var other = await catalog.GetAsync(owner, cancellationToken).ConfigureAwait(false);
        var (state, current) = await ReadOwnershipAsync(other, slice, cancellationToken).ConfigureAwait(false);

        return state is SliceState.Owned or SliceState.Closing or SliceState.Frozen && current > epoch;
    }

    /// <returns>Why it failed, or <see langword="null"/>.</returns>
    private async Task<Exception?> TryMoveAsync(
        SqlConnection control,
        Work move,
        Shard source,
        Shard target,
        long epoch,
        CancellationToken cancellationToken)
    {
        try
        {
            await MoveAsync(control, move, source, target, epoch, cancellationToken).ConfigureAwait(false);

            return null;
        }
#pragma warning disable CA1031 // Whatever it was, the slice has to be given back to its buyers.
        catch (Exception ex) when (ex is not SliceMoveKilledException)
#pragma warning restore CA1031
        {
            return ex;
        }
    }

    private async Task MoveAsync(
        SqlConnection control,
        Work move,
        Shard source,
        Shard target,
        long epoch,
        CancellationToken cancellationToken)
    {
        var slice = move.SliceId;

        MoveStarted(logger, slice, source.Name, target.Name);

        // A stopped process may have left it closed or frozen.
        await SetStateAsync(source, slice, SliceState.Owned, epoch, cancellationToken).ConfigureAwait(false);

        await using var from = await OpenAsync(source, isPooled: false, cancellationToken).ConfigureAwait(false);
        await using var to = await OpenAsync(target, isPooled: false, cancellationToken).ConfigureAwait(false);

        await PrepareTargetAsync(control, move, to, epoch + 1, cancellationToken).ConfigureAwait(false);
        Reach(SliceMoveStep.Announced);

        await TrackAsync(from, isOn: true, cancellationToken).ConfigureAwait(false);

        var previous = await ReadVersionAsync(from, cancellationToken).ConfigureAwait(false);
        var current = previous;

        await CopyChangesAsync(from, to, slice, since: null, cancellationToken).ConfigureAwait(false);
        await ListMissingAsync(from, slice, cancellationToken).ConfigureAwait(false);
        Reach(SliceMoveStep.Copied);

        // One more of them and the comparison have to fit into the pause.
        var limit = TimeSpan.FromMilliseconds(options.Value.LongestPauseMilliseconds);

        var last = TimeSpan.MaxValue;
        var before = previous;

        for (var pass = 0; ; pass++)
        {
            var watch = Stopwatch.StartNew();
            before = previous;
            (previous, current) = await CatchUpAsync(from, to, slice, previous, current, cancellationToken)
                .ConfigureAwait(false);

            // Under load each round trip is slow, however little there is to copy. When the rounds do not get
            // shorter any more, waiting longer does not help, and without this event's sales they will be.
            if (watch.Elapsed < limit / 5 || (watch.Elapsed < limit / 2 && watch.Elapsed > last * 0.8))
            {
                break;
            }

            last = watch.Elapsed;

            if (pass == MaxCatchUps)
            {
                throw new TimeoutException("Rows change faster than they can be copied.");
            }
        }

        await RequireNothingMissingAsync(from, slice, cancellationToken).ConfigureAwait(false);

        // Compared once here, where it may take as long as it likes. On a target that holds hundreds of
        // thousands of orders, reading every row of the slice takes longer than buyers may wait, and the
        // comparison is what used to make the move give up over and over (ADR 0024).
        var isVerified = await VerifyAsync(from, to, slice, cancellationToken).ConfigureAwait(false);
        Reach(SliceMoveStep.Verified);

        // The reporting copy of either shard would otherwise put rows of the old copy over newer ones.
        await using var reporting = await LockReportingAsync(source, target, cancellationToken)
            .ConfigureAwait(false);

        using var pause = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var paused = Stopwatch.StartNew();

        await SetStateAsync(source, slice, SliceState.Closing, epoch, cancellationToken).ConfigureAwait(false);
        pause.CancelAfter(limit);
        Reach(SliceMoveStep.Closed);

        try
        {
            await Task.Delay(options.Value.GraceMilliseconds, pause.Token).ConfigureAwait(false);

            // Waits for the writes that hold the shared lock.
            await SetStateAsync(source, slice, SliceState.Frozen, epoch, pause.Token).ConfigureAwait(false);
            Reach(SliceMoveStep.Frozen);

            // Goes back one round further than the others, as nothing comes after it. That costs hardly
            // anything: a round takes about as long for a few changes as for none.
            await CatchUpAsync(from, to, slice, before, current, pause.Token).ConfigureAwait(false);

            // Only what has been copied since the comparison above, which went back no further than this
            // catch-up does, so every row it did not prove equal is on that list.
            await CompareAsync(from, to, slice, isVerified ? "Since" : "All", pause.Token)
                .ConfigureAwait(false);
            Reach(SliceMoveStep.Compared);

            // Without the lock another process may be undoing this move right now.
            await RequireLocksAsync(control, move, pause.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SliceMoveKilledException
            && pause.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The pause would have been longer than {limit}.", ex);
        }

        // The point of no return. Not cancelled any more: an unknown outcome is worse than a late one.
        await SetStateAsync(source, slice, SliceState.Moved, epoch, CancellationToken.None).ConfigureAwait(false);
        Reach(SliceMoveStep.GivenUp);

        await TakeOverAsync(control, move, target).ConfigureAwait(false);
        Reach(SliceMoveStep.Listed);

        await control.ExecuteAsync(
            "UPDATE SliceMoves SET PausedMilliseconds = @Paused WHERE Id = @Id;",
            new { Paused = (int)paused.ElapsedMilliseconds, move.Id }).ConfigureAwait(false);
    }

    /// <summary>Does what is left once the source has given the slice up. Safe to repeat.</summary>
    private async Task CompleteAsync(SqlConnection control, Work move, Shard target)
    {
        await TakeOverAsync(control, move, target).ConfigureAwait(false);

        await using (var reporting = await LockReportingAsync(
            catalog.Get(move.SourceShard), target, CancellationToken.None).ConfigureAwait(false))
        {
            var arrival = await control.ExecuteScalarAsync<long?>(
                "SELECT ArrivalVersion FROM SliceMoves WHERE Id = @Id;", new { move.Id }).ConfigureAwait(false);

            await RewindReportingAsync(reporting, target, arrival).ConfigureAwait(false);
        }

        Reach(SliceMoveStep.Reported);

        await StopTrackingAsync(catalog.Get(move.SourceShard)).ConfigureAwait(false);

        await control.ExecuteAsync(
            """
            UPDATE SliceMoves
            SET    State = N'Done', CompletedAt = @Now, LastError = NULL, AttemptCount = AttemptCount + 1
            WHERE  Id = @Id;
            """,
            new { Now = timeProvider.GetUtcNow(), move.Id }).ConfigureAwait(false);

        MoveDone(logger, move.SliceId, target.Name);
    }

    private async Task TakeOverAsync(SqlConnection control, Work move, Shard target)
    {
        await using (var connection = await OpenAsync(target, isPooled: true, CancellationToken.None)
            .ConfigureAwait(false))
        {
            await connection.ExecuteAsync(
                """
                UPDATE SliceOwnership SET State = N'Owned', ChangedAt = @Now
                WHERE  SliceId = @SliceId AND State = N'Arriving';
                """,
                new { Now = timeProvider.GetUtcNow(), move.SliceId }).ConfigureAwait(false);
        }

        Reach(SliceMoveStep.Owned);

        await control.ExecuteAsync(
            "UPDATE Slices SET ShardName = @TargetShard WHERE Id = @SliceId;",
            new { move.TargetShard, move.SliceId }).ConfigureAwait(false);
    }

    private async Task<SliceMoveState> UndoAsync(
        SqlConnection control,
        Work move,
        Shard source,
        Shard target,
        Exception? failure)
    {
        MoveFailed(logger, move.SliceId, source.Name, target.Name, failure);

        var (_, epoch) = await ReadOwnershipAsync(source, move.SliceId, CancellationToken.None)
            .ConfigureAwait(false);

        // First of all, because buyers are waiting. A sale that hangs can hold this up, as it did the freeze.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await SetStateAsync(source, move.SliceId, SliceState.Owned, epoch, CancellationToken.None)
                    .ConfigureAwait(false);

                break;
            }
            catch (SqlException) when (attempt < 5)
            {
                await Task.Delay(BetweenAttempts, CancellationToken.None).ConfigureAwait(false);
            }
        }

        await StopTrackingAsync(source).ConfigureAwait(false);

        var now = timeProvider.GetUtcNow();
        var attempts = move.AttemptCount + 1;
        var isLast = attempts >= options.Value.MaxAttempts;
        var state = isLast ? SliceMoveState.Cancelled : SliceMoveState.Requested;
        var error = failure?.ToString() ?? "Unknown.";

        // Doubling, because an attempt that reaches the pause costs buyers a wait whether it succeeds or not.
        var wait = Math.Min(
            (long)options.Value.RetryAfterSeconds << Math.Min(move.AttemptCount, 30),
            options.Value.LongestRetrySeconds);

        await control.ExecuteAsync(
            """
            UPDATE SliceMoves
            SET    State = @State, AttemptCount = AttemptCount + 1, LastError = @Error,
                   NextAttemptAt = @Next, CompletedAt = @Completed
            WHERE  Id = @Id;
            """,
            new
            {
                State = state.ToString(),
                Error = error.Length > SliceMove.MaxErrorLength ? error[..SliceMove.MaxErrorLength] : error,
                Next = now.AddSeconds(wait),
                Completed = isLast ? now : (DateTimeOffset?)null,
                move.Id,
            }).ConfigureAwait(false);

        // What was copied stays hidden, and the next attempt deletes it. After the last one nobody would.
        if (isLast)
        {
            await using var connection = await OpenAsync(target, isPooled: true, CancellationToken.None)
                .ConfigureAwait(false);

            if ((await ReadOwnershipAsync(target, move.SliceId, CancellationToken.None).ConfigureAwait(false))
                .State == SliceState.Arriving)
            {
                await DeleteRowsAsync(connection, move.SliceId, SliceState.Arriving, CancellationToken.None)
                    .ConfigureAwait(false);
                await connection.ExecuteAsync(
                    "DELETE FROM SliceOwnership WHERE SliceId = @SliceId AND State = N'Arriving';",
                    new { move.SliceId }).ConfigureAwait(false);
            }
        }

        return state;
    }

    private async Task PrepareTargetAsync(
        SqlConnection control,
        Work move,
        SqlConnection to,
        long epoch,
        CancellationToken cancellationToken)
    {
        var state = await to.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT State FROM SliceOwnership WHERE SliceId = @SliceId;",
            new { move.SliceId },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (state is not null)
        {
            var left = Enum.Parse<SliceState>(state);

            if (left is not (SliceState.Moved or SliceState.Arriving))
            {
                throw new InvalidOperationException(
                    $"Slice {move.SliceId} is '{state}' on shard '{move.TargetShard}' already.");
            }

            // Left by a failed attempt, or from when the slice was here before. The source has all of it.
            await DeleteRowsAsync(to, move.SliceId, left, cancellationToken).ConfigureAwait(false);
            await to.ExecuteAsync(new CommandDefinition(
                "DELETE FROM SliceOwnership WHERE SliceId = @SliceId;",
                new { move.SliceId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        }

        move.ArrivalVersion = await to.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT CHANGE_TRACKING_CURRENT_VERSION();", cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        await to.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO SliceOwnership (SliceId, State, Epoch, ChangedAt)
            VALUES (@SliceId, N'Arriving', @Epoch, @Now);
            """,
            new { move.SliceId, Epoch = epoch, Now = timeProvider.GetUtcNow() },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        await control.ExecuteAsync(new CommandDefinition(
            "UPDATE SliceMoves SET State = N'Running', ArrivalVersion = @ArrivalVersion WHERE Id = @Id;",
            new { move.ArrivalVersion, move.Id },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private async Task<(long Previous, long Current)> CatchUpAsync(
        SqlConnection from,
        SqlConnection to,
        int slice,
        long previous,
        long current,
        CancellationToken cancellationToken)
    {
        // Read before the rows. The changes of the pass before are read again: a transaction can get its
        // number before the others and become visible after them.
        var now = await ReadVersionAsync(from, cancellationToken).ConfigureAwait(false);
        await CopyChangesAsync(from, to, slice, previous, cancellationToken).ConfigureAwait(false);

        return (current, now);
    }

    private async Task CopyChangesAsync(
        SqlConnection from,
        SqlConnection to,
        int slice,
        long? since,
        CancellationToken cancellationToken)
    {
        await CopySigningKeysAsync(from, to, slice, cancellationToken).ConfigureAwait(false);

        if (since is null)
        {
            // Without parameters: SQL Server drops a temporary table that a statement with parameters created
            // as soon as that statement ends.
            var lists = string.Join('\n', _tables.Select((table, i) =>
            {
                var (name, key) = (table.Table.Name, CopiedTable.List(table.Table.Key));

                return $"""
                    SELECT TOP (0) {key} INTO #All{i} FROM [{name}];
                    CREATE UNIQUE CLUSTERED INDEX IX ON #All{i} ({key});
                    SELECT TOP (0) {key} INTO #Since{i} FROM [{name}];
                    CREATE UNIQUE CLUSTERED INDEX IX ON #Since{i} ({key});
                    SELECT TOP (0) {key} INTO #Missing{i} FROM [{name}];
                    SELECT TOP (0) {key}, CAST(0 AS bit) AS IsDeleted INTO #Changes{i} FROM [{name}];
                    SELECT TOP (0) {key} INTO #Open{i} FROM [{name}];
                    CREATE TABLE #Passes{i} (StartedAt datetimeoffset NOT NULL);
                    SELECT TOP (0) IDENTITY(bigint, 1, 1) AS N, {key}, CAST(0 AS bit) AS IsDeleted
                    INTO   #Keys{i} FROM [{name}];
                    CREATE UNIQUE CLUSTERED INDEX IX ON #Keys{i} (N);
                    {RowCopier.Create(table.Table, $"#Incoming{i}")}
                    """;
            }));

            await from.ExecuteAsync(new CommandDefinition(lists, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            await to.ExecuteAsync(new CommandDefinition(lists, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
        }

        // Rows that belong to others are listed first. Whoever they belong to was there before them, and so
        // is listed too. One statement for each table, all sent at once.
        var changed = (await from.QueryAsync<(int Table, long Rows, long Deleted)>(new CommandDefinition(
            string.Join('\n', Enumerable.Range(0, _tables.Count).Reverse().Select(i => ListChanges(i, since)))
                + $"""

                SELECT * FROM (
                    {string.Join(" UNION ALL ", Enumerable.Range(0, _tables.Count).Select(i =>
                        $"SELECT {i} AS N, COUNT_BIG(*) AS R, COUNT_BIG(NULLIF(IsDeleted, 0)) AS D FROM #Keys{i}"))}
                ) counts;
                """,
            new { Slice = slice, Since = since, Now = timeProvider.GetUtcNow() },
            commandTimeout: 0,
            cancellationToken: cancellationToken)).ConfigureAwait(false))
            .OrderBy(row => row.Table)
            .ToArray();

        for (var i = _tables.Count - 1; i >= 0; i--)
        {
            if (changed[i].Deleted > 0)
            {
                await DeleteDeletedAsync(from, to, i, slice, cancellationToken).ConfigureAwait(false);
            }
        }

        for (var i = 0; i < _tables.Count; i++)
        {
            var (table, _, _, unique) = _tables[i];
            var onKey = string.Join(" AND ", table.Key.Select(column => $"t.[{column}] = k.[{column}]"));

            for (var first = 1L; first <= changed[i].Rows; first += BatchSize)
            {
                await RowCopier.CopyAsync(
                    from,
                    to,
                    table,
                    $"""
                    #Keys{i} k INNER LOOP JOIN [{table.Name}] t ON {onKey}
                    WHERE k.N BETWEEN @First AND @Last AND k.IsDeleted = 0
                    """,
                    new Dictionary<string, object>
                    {
                        ["@First"] = first,
                        ["@Last"] = first + BatchSize - 1,
                        ["@Slice"] = slice,
                        ["@Hidden"] = nameof(SliceState.Arriving),
                    },
                    unique,
                    $"#Incoming{i}",
                    (ShowHidden, $"{HideAgain}\n{AddToList(table, i, $"#Incoming{i}", since is null)}"),
                    cancellationToken).ConfigureAwait(false);

                Reach(SliceMoveStep.PartlyCopied);
            }
        }
    }

    /// <summary>SQL that puts the keys of a table's changed rows into its temporary table.</summary>
    private string ListChanges(int index, long? since)
    {
        if (!_tables[index].IsTracked)
        {
            return ListNewRecords(index, isFirst: since is null);
        }

        var (table, sliceOf, _, _) = _tables[index];
        var keys = CopiedTable.List(table.Key);
        var onKey = string.Join(" AND ", table.Key.Select(column => $"t.[{column}] = c.[{column}]"));

        // What was deleted no longer says which slice it was in. The target checks that before deleting.
        var rows = since is null
            ? $"SELECT {CopiedTable.List(table.Key, "t")}, 0 FROM [{table.Name}] t WHERE {sliceOf} = @Slice"
            : $"""
                SELECT {CopiedTable.List(table.Key, "c")}, 0
                FROM   #Changes{index} c INNER LOOP JOIN [{table.Name}] t WITH (FORCESEEK) ON {onKey}
                WHERE  c.IsDeleted = 0 AND {sliceOf} = @Slice
                UNION ALL
                SELECT {CopiedTable.List(table.Key, "c")}, 1 FROM #Changes{index} c WHERE c.IsDeleted = 1
                """;

        // Listed on their own first. In one statement with the table, a join hint also applies to what is
        // inside CHANGETABLE, which then goes through the changes of the last days and not only the new ones.
        // And one row at a time by its key: otherwise SQL Server, which cannot tell how many rows a slice has,
        // looks through all of the slice's rows again for every change.
        var changes = since is null
            ? string.Empty
            : $"""
                TRUNCATE TABLE #Changes{index};

                INSERT INTO #Changes{index} ({keys}, IsDeleted)
                SELECT {CopiedTable.List(table.Key, "c")}, CASE c.SYS_CHANGE_OPERATION WHEN 'D' THEN 1 ELSE 0 END
                FROM   CHANGETABLE(CHANGES [{table.Name}], @Since) c
                {FewProcessors}
                """;

        return $"""
            {changes}

            TRUNCATE TABLE #Keys{index};

            INSERT INTO #Keys{index} ({keys}, IsDeleted)
            {rows}
            {FewProcessors}

            {AddToList(table, index, $"#Keys{index}", since is null, "s.IsDeleted = 0 AND")}
            """;
    }

    /// <summary>The same for idempotency records, which are not tracked.</summary>
    /// <remarks>
    /// One is written when a request begins, and changed or deleted once when it ends. So those that are new
    /// are enough, and those that were not finished the last time. New ones are found by their number. One that
    /// was being inserted during the last pass may have a lower number than others that pass saw, so this goes
    /// back further.
    /// </remarks>
    private string ListNewRecords(int index, bool isFirst)
    {
        var name = _tables[index].Table.Name;
        var rows = isFirst
            ? $"SELECT t.[Id], 0 FROM [{name}] t WHERE t.[SliceId] = @Slice"
            : $"""
                SELECT t.[Id], 0
                FROM   [{name}] t
                WHERE  t.[Sequence] >= @First AND t.[SliceId] = @Slice
                  AND  NOT EXISTS (SELECT 1 FROM #All{index} a WHERE a.[Id] = t.[Id])
                UNION ALL
                SELECT o.[Id], CASE WHEN EXISTS (SELECT 1 FROM [{name}] t WHERE t.[Id] = o.[Id]) THEN 0 ELSE 1 END
                FROM   #Open{index} o
                """;

        return $"""
            DECLARE @First bigint = (
                SELECT MIN(t.[Sequence]) FROM [{name}] t
                WHERE  t.[Status] IN ({(int)IdempotencyStatus.InProgress}, {(int)IdempotencyStatus.Completed})
                  AND  t.[CreatedAt] >= DATEADD(second, -{LongestInsert}, (SELECT MAX(StartedAt) FROM #Passes{index})));

            INSERT INTO #Passes{index} VALUES (@Now);
            TRUNCATE TABLE #Keys{index};

            INSERT INTO #Keys{index} ([Id], IsDeleted)
            {rows}
            {FewProcessors}

            {AddToList(_tables[index].Table, index, $"#Keys{index}", isFirst, "s.IsDeleted = 0 AND")}

            TRUNCATE TABLE #Open{index};

            INSERT INTO #Open{index}
            SELECT t.[Id] FROM [{name}] t
            WHERE  t.[Status] = {(int)IdempotencyStatus.InProgress} AND t.[SliceId] = @Slice
              AND  EXISTS (SELECT 1 FROM #All{index} a WHERE a.[Id] = t.[Id])
            {FewProcessors}
            """;
    }

    private async Task DeleteDeletedAsync(
        SqlConnection from,
        SqlConnection to,
        int index,
        int slice,
        CancellationToken cancellationToken)
    {
        var (table, sliceOf, _, _) = _tables[index];
        var onKey = string.Join(" AND ", table.Key.Select(column => $"t.[{column}] = d.[{column}]"));

        await to.ExecuteAsync(new CommandDefinition(
            $"""
            DROP TABLE IF EXISTS #Deleted;
            SELECT TOP (0) {CopiedTable.List(table.Key)} INTO #Deleted FROM [{table.Name}];
            """,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        await using (var read = from.CreateCommand())
        {
#pragma warning disable CA2100 // Every name comes from the EF Core model.
            read.CommandText =
                $"SELECT DISTINCT {CopiedTable.List(table.Key)} FROM #Keys{index} WHERE IsDeleted = 1;";
#pragma warning restore CA2100

            await using var rows = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            using var bulk = new SqlBulkCopy(to) { DestinationTableName = "#Deleted" };
            await bulk.WriteToServerAsync(rows, cancellationToken).ConfigureAwait(false);
        }

        // Only rows of this slice: another one may have moved here earlier, and the clean-up of its old copy
        // on the source is a deletion too.
        await to.ExecuteAsync(new CommandDefinition(
            $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            {ShowHidden}
            DELETE t FROM #Deleted d INNER LOOP JOIN [{table.Name}] t WITH (FORCESEEK) ON {onKey}
            WHERE  {sliceOf} = @Slice;
            {HideAgain}
            COMMIT TRANSACTION;
            """,
            new { Slice = slice, Hidden = nameof(SliceState.Arriving) },
            commandTimeout: 0,
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies the keys that signed the slice's barcodes. Every shard makes its own, and a gate looks for a
    /// ticket's key on the shard that has the ticket.
    /// </summary>
    private async Task CopySigningKeysAsync(
        SqlConnection from,
        SqlConnection to,
        int slice,
        CancellationToken cancellationToken) =>
        await RowCopier.CopyAsync(
            from,
            to,
            CopiedTable.For(context.Model, typeof(Domain.Tickets.OrganizationSigningKey)),
            """
            OrganizationSigningKeys t
            WHERE t.OrganizationId IN (SELECT p.OrganizationId FROM Products p WHERE dbo.SliceOf(p.Id) = @Slice)
            """,
            new Dictionary<string, object> { ["@Slice"] = slice },
            [],
            incoming: null,
            (string.Empty, string.Empty),
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Adds rows to the lists of what was copied. Comparing goes by these lists, because looking through whole
    /// tables would take too long while buyers wait. <c>#All</c> holds every row of the slice; <c>#Since</c>
    /// only those copied since the two copies were last compared, which is all the pause has to look at.
    /// </summary>
    /// <param name="table">The table the rows belong to.</param>
    /// <param name="index">Its number, which names the temporary tables.</param>
    /// <param name="from">The temporary table to read the keys from.</param>
    /// <param name="isFirst">
    /// Whether this is the pass that copies the whole slice. Its rows are left off <c>#Since</c>: the
    /// comparison before the pause empties it again, so filling it would only make that pass slower.
    /// </param>
    /// <param name="condition">A condition on the rows of <paramref name="from"/>, ending in <c>AND</c>.</param>
    /// <returns>The statements.</returns>
    private static string AddToList(
        CopiedTable table,
        int index,
        string from,
        bool isFirst,
        string condition = "") =>
        string.Join('\n', (isFirst ? [$"#All{index}"] : new[] { $"#All{index}", $"#Since{index}" })
            .Select(list => $"""
                INSERT INTO {list} ({CopiedTable.List(table.Key)})
                SELECT DISTINCT {CopiedTable.List(table.Key, "s")} FROM {from} s
                WHERE  {condition} NOT EXISTS (SELECT 1 FROM {list} t WHERE {RowCopier.Same(table.Key)})
                {FewProcessors}
                """));

    /// <summary>Looks through the whole tables once for rows that are not on the lists.</summary>
    private async Task ListMissingAsync(SqlConnection from, int slice, CancellationToken cancellationToken)
    {
        for (var i = 0; i < _tables.Count; i++)
        {
            var (table, sliceOf, _, _) = _tables[i];

            await from.ExecuteAsync(new CommandDefinition(
                $"""
                INSERT INTO #Missing{i}
                SELECT {CopiedTable.List(table.Key, "s")} FROM [{table.Name}] s
                WHERE  {sliceOf.Replace("t.", "s.", StringComparison.Ordinal)} = @Slice
                  AND  NOT EXISTS (SELECT 1 FROM #All{i} t WHERE {RowCopier.Same(table.Key)});
                """,
                new { Slice = slice },
                commandTimeout: 0,
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        }
    }

    /// <summary>Checks that the changes copied since then included every one of those rows.</summary>
    private async Task RequireNothingMissingAsync(
        SqlConnection from,
        int slice,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < _tables.Count; i++)
        {
            var (table, _, _, _) = _tables[i];
            var missing = await from.ExecuteScalarAsync<int>(new CommandDefinition(
                $"""
                SELECT COUNT(*) FROM #Missing{i} s
                WHERE  EXISTS (SELECT 1 FROM [{table.Name}] t WHERE {RowCopier.Same(table.Key)})
                  AND  NOT EXISTS (SELECT 1 FROM #All{i} t WHERE {RowCopier.Same(table.Key)});
                """,
                commandTimeout: 0,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            if (missing > 0)
            {
                throw new InvalidOperationException(
                    $"{missing} rows of slice {slice} in {table.Name} were not copied.");
            }
        }
    }

    /// <summary>
    /// Compares the two copies before the pause, while there is time, and empties the list of what has been
    /// copied since.
    /// </summary>
    /// <param name="from">The source.</param>
    /// <param name="to">The target.</param>
    /// <param name="slice">The slice.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// Whether the copies matched, and so whether the comparison in the pause may look only at what has
    /// changed since.
    /// </returns>
    /// <remarks>
    /// <para>
    /// This runs while the slice is still selling, so it reads the whole of both copies without holding
    /// anybody up, and leaves the target's pages in memory for the comparison that follows.
    /// </para>
    /// <para>
    /// A difference here means nothing on its own: a row changed on the source after it was copied is
    /// different until the next pass copies it again, which is the normal course of a move. So it is only
    /// reported, never thrown. What it costs is the narrow comparison: the pause then reads everything, as it
    /// did before, which is slow but never wrong.
    /// </para>
    /// </remarks>
    private async Task<bool> VerifyAsync(
        SqlConnection from,
        SqlConnection to,
        int slice,
        CancellationToken cancellationToken)
    {
        // Emptied first: whatever is copied from now on, including anything that changes while this runs, has
        // to be compared again in the pause.
        var empty = string.Join(
            '\n',
            Enumerable.Range(0, _tables.Count).Select(i => $"TRUNCATE TABLE #Since{i};"));

        foreach (var connection in new[] { from, to })
        {
            await connection.ExecuteAsync(new CommandDefinition(empty, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
        }

        var different = await FindDifferencesAsync(from, to, slice, "All", cancellationToken)
            .ConfigureAwait(false);

        if (different.Count == 0)
        {
            return true;
        }

        var tables = string.Join(", ", different);
        CopiesDifferYet(logger, slice, tables);

        return false;
    }

    /// <summary>Checks that the two copies are the same, and refuses to go on when they are not.</summary>
    /// <param name="from">The source.</param>
    /// <param name="to">The target.</param>
    /// <param name="slice">The slice.</param>
    /// <param name="list">
    /// <c>Since</c> to compare only what was copied since <see cref="VerifyAsync"/> proved the rest equal,
    /// or <c>All</c> to compare every row of the slice.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when they are the same.</returns>
    private async Task CompareAsync(
        SqlConnection from,
        SqlConnection to,
        int slice,
        string list,
        CancellationToken cancellationToken)
    {
        var different = await FindDifferencesAsync(from, to, slice, list, cancellationToken)
            .ConfigureAwait(false);

        if (different.Count > 0)
        {
            throw new InvalidOperationException(
                $"The copies of slice {slice} differ in {string.Join(", ", different)}.");
        }
    }

    /// <summary>Names the tables whose two copies do not hold the same rows.</summary>
    private async Task<IReadOnlyList<string>> FindDifferencesAsync(
        SqlConnection from,
        SqlConnection to,
        int slice,
        string list,
        CancellationToken cancellationToken)
    {
        var counts = string.Join(
            "\nUNION ALL\n",
            _tables.Index().Where(table => table.Item.Check != SliceCheck.Nothing).Select(entry =>
            {
                var (i, table) = entry;

                return $"""
                SELECT '{table.Table.Name}' AS Name, COUNT_BIG(*) AS Number,
                       {(table.Check == SliceCheck.Everything
                            ? $"CHECKSUM_AGG(BINARY_CHECKSUM({CopiedTable.List(table.Table.Columns, "t")}))"
                            : "0")} AS Total
                FROM   #{list}{i} s
                       INNER LOOP JOIN [{table.Table.Name}] t WITH (FORCESEEK)
                       ON {RowCopier.Same(table.Table.Key)}
                """;
            }));

        var here = from.QueryAsync<(string, long, int?)>(new CommandDefinition(
            counts + ";", cancellationToken: cancellationToken));

        var there = to.QueryAsync<(string, long, int?)>(new CommandDefinition(
            $"""
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            {ShowHidden}
            {counts};
            {HideAgain}
            COMMIT TRANSACTION;
            """,
            new { Slice = slice, Hidden = nameof(SliceState.Arriving) },
            cancellationToken: cancellationToken));

        await Task.WhenAll(here, there).ConfigureAwait(false);

        return
        [
            .. (await here.ConfigureAwait(false))
                .Except(await there.ConfigureAwait(false))
                .Select(row => row.Item1),
        ];
    }

    private async Task DeleteRowsAsync(
        SqlConnection connection,
        int slice,
        SliceState hidden,
        CancellationToken cancellationToken)
    {
        foreach (var (table, sliceOf, _, _) in _tables.Reverse())
        {
            int deleted;

            do
            {
                deleted = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    $"""
                    SET NOCOUNT ON;
                    SET XACT_ABORT ON;
                    DECLARE @Deleted int;
                    BEGIN TRANSACTION;
                    {ShowHidden}
                    DELETE TOP (@Limit) t FROM [{table.Name}] t WHERE {sliceOf} = @Slice;
                    SET @Deleted = @@ROWCOUNT;
                    {HideAgain}
                    COMMIT TRANSACTION;
                    SELECT @Deleted;
                    """,
                    new { Slice = slice, Hidden = hidden.ToString(), Limit = BatchSize },
                    commandTimeout: 0,
                    cancellationToken: cancellationToken)).ConfigureAwait(false);
            }
            while (deleted == BatchSize);
        }
    }

    private async Task SetStateAsync(
        Shard shard,
        int slice,
        SliceState state,
        long epoch,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(shard, isPooled: true, cancellationToken)
            .ConfigureAwait(false);

        // Each state only from the one before it, so a process that lost its lock cannot go on.
        var allowed = state switch
        {
            SliceState.Owned => "N'Owned', N'Closing', N'Frozen'",
            SliceState.Closing => "N'Owned'",
            SliceState.Frozen => "N'Closing'",
            SliceState.Moved => "N'Frozen'",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
        };

        var changed = await connection.ExecuteAsync(new CommandDefinition(
            $"""
            UPDATE SliceOwnership SET State = @State, ChangedAt = @Now
            WHERE  SliceId = @Slice AND Epoch = @Epoch AND State IN ({allowed});
            """,
            new { State = state.ToString(), Now = timeProvider.GetUtcNow(), Slice = slice, Epoch = epoch },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (changed != 1)
        {
            throw new InvalidOperationException(
                $"Slice {slice} on shard '{shard.Name}' could not become '{state}': something else changed it.");
        }
    }

    private static async Task<(SliceState? State, long Epoch)> ReadOwnershipAsync(
        Shard shard,
        int slice,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(shard, isPooled: true, cancellationToken)
            .ConfigureAwait(false);

        var (state, epoch) = await connection.QuerySingleOrDefaultAsync<(string?, long)>(new CommandDefinition(
            "SELECT State, Epoch FROM SliceOwnership WHERE SliceId = @Slice;",
            new { Slice = slice },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        return (state is null ? null : Enum.Parse<SliceState>(state), epoch);
    }

    private static async Task<long> ReadVersionAsync(
        SqlConnection connection,
        CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT CHANGE_TRACKING_CURRENT_VERSION();", cancellationToken: cancellationToken))
            .ConfigureAwait(false)
        ?? throw new InvalidOperationException(
            "The shard does not record its changes. Run 'EXEC dbo.StartChangeTracking' there.");

    /// <summary>Starts or stops recording changes in the tables the reporting copy does not need.</summary>
    /// <remarks>Only during a move, because recording costs every sale something (ADR 0021).</remarks>
    private async Task TrackAsync(SqlConnection connection, bool isOn, CancellationToken cancellationToken)
    {
        var always = ReportingCopier.ListTrackedTables(context.Model);
        var recorded = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT OBJECT_NAME(object_id) FROM sys.change_tracking_tables;",
            cancellationToken: cancellationToken)).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);

        foreach (var name in _tables
            .Where(table => table.IsTracked || !isOn)
            .Select(table => table.Table.Name)
            .Where(name => !always.Contains(name) || isOn)
            .Where(name => recorded.Contains(name) != isOn))
        {
            // The statement needs the table for itself for a moment. It gives up quickly, because everybody
            // who comes after it has to wait as well.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await connection.ExecuteAsync(new CommandDefinition(
                        $"""
                        SET LOCK_TIMEOUT 300;
                        ALTER TABLE dbo.[{name}] {(isOn ? "ENABLE" : "DISABLE")} CHANGE_TRACKING;
                        """,
                        cancellationToken: cancellationToken)).ConfigureAwait(false);

                    break;
                }
                catch (SqlException ex) when (ex.Number == 1222 && attempt < 40)
                {
                    await Task.Delay(BetweenAttempts, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "SET LOCK_TIMEOUT -1;", cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private async Task StopTrackingAsync(Shard shard)
    {
        try
        {
            await using var connection = await OpenAsync(shard, isPooled: false, CancellationToken.None)
                .ConfigureAwait(false);
            await TrackAsync(connection, isOn: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SqlException ex)
        {
            // It only costs some speed, and the next move from this shard tries again.
            TrackingLeftOn(logger, shard.Name, ex);
        }
    }

    /// <summary>Keeps the reporting copy of both shards still until the connection is closed.</summary>
    private async Task<SqlConnection?> LockReportingAsync(
        Shard source,
        Shard target,
        CancellationToken cancellationToken)
    {
        if (!catalog.HasReportingDatabase)
        {
            return null;
        }

        var connection = await OpenAsync(catalog.Reporting, isPooled: false, cancellationToken)
            .ConfigureAwait(false);

        foreach (var name in new[] { source.Name, target.Name }.Order(StringComparer.Ordinal))
        {
            if (!await TryLockAsync(
                connection, ReportingCopier.LockFor(name), TimeSpan.FromMinutes(2), cancellationToken)
                .ConfigureAwait(false))
            {
                await connection.DisposeAsync().ConfigureAwait(false);

                throw new TimeoutException($"The reporting copy of shard '{name}' did not pause.");
            }
        }

        return connection;
    }

    private static async Task RewindReportingAsync(SqlConnection? reporting, Shard target, long? arrival)
    {
        if (reporting is null || arrival is null)
        {
            return;
        }

        await reporting.ExecuteAsync(
            """
            UPDATE ReportingCopies
            SET    Version = IIF(Version < @arrival, Version, @arrival),
                   PreviousVersion = IIF(PreviousVersion < @arrival, PreviousVersion, @arrival)
            WHERE  ShardName = @Name;
            """,
            new { arrival, target.Name }).ConfigureAwait(false);
    }

    private static async Task<bool> TryLockAsync(
        SqlConnection connection,
        string resource,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            """
            DECLARE @Result int;
            EXEC @Result = sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive',
                                         @LockOwner = 'Session', @LockTimeout = @Timeout;
            SELECT @Result;
            """,
            new { Resource = resource, Timeout = (int)timeout.TotalMilliseconds },
            commandTimeout: 0,
            cancellationToken: cancellationToken)).ConfigureAwait(false) >= 0;

    private static async Task RequireLocksAsync(
        SqlConnection control,
        Work move,
        CancellationToken cancellationToken)
    {
        foreach (var name in new[] { move.SourceShard, move.TargetShard })
        {
            var mode = await control.ExecuteScalarAsync<string>(new CommandDefinition(
                "SELECT APPLOCK_MODE('public', @Resource, 'Session');",
                new { Resource = $"ticketing-slice-move:{name}" },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            if (mode != "Exclusive")
            {
                throw new InvalidOperationException($"The lock on moves of shard '{name}' was lost.");
            }
        }
    }

    private static async Task<SqlConnection> OpenAsync(
        Shard shard,
        bool isPooled,
        CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(
            new SqlConnectionStringBuilder(shard.ConnectionString)
            {
                Pooling = isPooled,

                // Reconnecting silently would lose the session's locks and temporary tables.
                ConnectRetryCount = 0,
            }.ConnectionString);

        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }

    private void Reach(SliceMoveStep step)
    {
        if (IsKilledAt?.Invoke(step) == true)
        {
            throw new SliceMoveKilledException();
        }
    }

    [LoggerMessage(EventId = 1940, Level = LogLevel.Information,
        Message = "Moving slice {Slice} from shard {Source} to {Target}.")]
    private static partial void MoveStarted(ILogger logger, int slice, string source, string target);

    [LoggerMessage(EventId = 1941, Level = LogLevel.Information, Message = "Slice {Slice} is on shard {Target}.")]
    private static partial void MoveDone(ILogger logger, int slice, string target);

    [LoggerMessage(EventId = 1942, Level = LogLevel.Warning,
        Message = "Slice {Slice} stays on shard {Source} for now. Moving it to {Target} failed.")]
    private static partial void MoveFailed(
        ILogger logger, int slice, string source, string target, Exception? exception);

    [LoggerMessage(EventId = 1943, Level = LogLevel.Information,
        Message = "Deleted the old copy of slice {Slice} from shard {Shard}.")]
    private static partial void OldCopyDeleted(ILogger logger, int slice, string shard);

    [LoggerMessage(EventId = 1944, Level = LogLevel.Error,
        Message = "The old copy of slice {Slice} on shard {Shard} is kept: no other shard says it owns the slice.")]
    private static partial void OldCopyNeeded(ILogger logger, int slice, string shard);

    [LoggerMessage(EventId = 1945, Level = LogLevel.Warning,
        Message = "Shard {Shard} still records changes that only a move needs.")]
    private static partial void TrackingLeftOn(ILogger logger, string shard, Exception exception);

    [LoggerMessage(EventId = 1946, Level = LogLevel.Information,
        Message = "The copies of slice {Slice} do not match yet in {Tables}. Sales are still coming in, so the "
            + "pause will compare every row instead of only the latest ones.")]
    private static partial void CopiesDifferYet(ILogger logger, int slice, string tables);

    private sealed class Work
    {
        public int Id { get; init; }

        public int SliceId { get; init; }

        public string SourceShard { get; init; } = string.Empty;

        public string TargetShard { get; init; } = string.Empty;

        public SliceMoveState State { get; init; }

        public int AttemptCount { get; init; }

        public long? ArrivalVersion { get; set; }
    }
}
