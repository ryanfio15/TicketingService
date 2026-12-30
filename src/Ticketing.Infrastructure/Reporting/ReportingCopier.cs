using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Partners;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Reconciliation;
using Ticketing.Domain.Sharding;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Venues;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Reporting;

/// <summary>
/// Brings the reporting database up to date with the scope's shard (ADR 0021).
/// </summary>
/// <param name="catalog">The configured databases.</param>
/// <param name="session">Which shard the current scope works on.</param>
/// <param name="context">Supplies the table and column names.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// SQL Server's change tracking says which rows changed since the last pass, and they are copied whole.
/// Copying a row twice is therefore harmless, and a pass that stopped half-way is simply done again.
/// </para>
/// <para>
/// Nothing is ever deleted from the copy, because nothing here is ever deleted (invariant 8).
/// </para>
/// </remarks>
public sealed partial class ReportingCopier(
    ShardCatalog catalog,
    ShardSession session,
    TicketingDbContext context,
    TimeProvider timeProvider,
    ILogger<ReportingCopier> logger)
{
    /// <summary>How many rows of a table are copied in one transaction.</summary>
    private const int BatchSize = 10_000;

    /// <summary>How many versions the pass after a first copy goes back. See <see cref="SaveAsync"/>.</summary>
    private const int FirstOverlap = 1_000;

    /// <summary>The changed ids of the batch being copied.</summary>
    private const string Batch = "SELECT Id FROM #Changed WHERE N BETWEEN @From AND @To";

    /// <summary>What is copied, in this order. <c>StartChangeTracking</c> lists the same tables.</summary>
    private static readonly Source[] Sources =
    [
        // Every shard has a copy of these three. The originals are in the control database.
        new(typeof(Venue)) { ControlOnly = true },
        new(typeof(Partner)) { ControlOnly = true },
        new(typeof(Channel)) { ControlOnly = true },
        new(typeof(Product)),
        new(typeof(Slot)),
        new(typeof(Order))
        {
            // An exchange at the same price adds a line and leaves the order's own row as it was.
            AlsoChanged = """
                SELECT e.OrderId
                FROM   CHANGETABLE(CHANGES Exchanges, @Since) c
                       INNER JOIN Exchanges e ON e.Id = c.Id
                """,
            With =
            [
                (typeof(OrderLine), $"t.OrderId IN ({Batch})"),

                // Only to know which pool a ticket was sold from, which never changes. Tracking every hold
                // would cost each buyer something for that.
                (typeof(Hold), $"t.Id IN (SELECT l.HoldId FROM OrderLines l WHERE l.OrderId IN ({Batch}))"),
            ],
        },
        new(typeof(ShardTaskReceipt))
        {
            // The holds of an order that is in another database.
            Filter = "t.Kind IN ('Sell', 'IssueReplacements') AND t.Outcome = 'Done'",
            CopiesItself = false,
            With =
            [
                (typeof(Hold), $"""
                    t.Id IN (
                        SELECT line.HoldId
                        FROM   ShardTaskReceipts r
                               CROSS APPLY OPENJSON(r.Payload)
                               WITH (HoldId uniqueidentifier '$.HoldId') line
                        WHERE  r.Id IN ({Batch}))
                    """),
            ],
        },
        new(typeof(Payment)),
        new(typeof(Ticket)),
        new(typeof(Refund)) { With = [(typeof(RefundTicket), $"t.RefundId IN ({Batch})")] },
        new(typeof(Exchange)),
        new(typeof(Redemption)),

        // Who voided a ticket is only on the audit row.
        new(typeof(AuditEntry)) { Filter = "t.EntityName = 'Ticket' AND t.Action = 'Voided'" },
        new(typeof(ReconciliationFinding)),
        new(typeof(InventoryPool)),
    ];

    /// <summary>Copies everything that changed on the scope's shard since the last pass.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many changed rows were found. Zero when there is no reporting database.</returns>
    public async Task<long> CopyAsync(CancellationToken cancellationToken)
    {
        if (!catalog.HasReportingDatabase)
        {
            return 0;
        }

        var shard = session.Current;
        var startedAt = timeProvider.GetUtcNow();

        // Not pooled: closing it ends the session, which is what gives the lock back. The lock is on the
        // connection that writes, so a copier that lost it cannot overwrite newer rows with older ones.
        await using var target = new SqlConnection(
            new SqlConnectionStringBuilder(catalog.Reporting.ConnectionString) { Pooling = false }
                .ConnectionString);
        await target.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (!await TryLockAsync(target, shard, cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        await using var source = new SqlConnection(shard.ConnectionString);
        await source.OpenAsync(cancellationToken).ConfigureAwait(false);

        var last = await target
            .QuerySingleOrDefaultAsync<Progress>(new CommandDefinition(
                "SELECT Version, PreviousVersion FROM ReportingCopies WHERE ShardName = @Name;",
                new { shard.Name },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        // Read before any row: what changes from here on is found by the next pass.
        var (current, oldest) = await ReadVersionsAsync(source, shard, cancellationToken)
            .ConfigureAwait(false);

        // Behind by more than the shard remembers, or the shard was restored from an older backup.
        var everything = last is null || last.PreviousVersion < oldest || last.Version > current;
        var changed = 0L;

        if (everything)
        {
            CopyingEverything(logger, shard.Name);
        }

        if (everything || last!.PreviousVersion < current)
        {
            foreach (var table in Sources.Where(table => !table.ControlOnly || shard.IsControl))
            {
                changed += await CopyAsync(
                    source, target, table, everything ? null : last!.PreviousVersion, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Changes that were forgotten meanwhile may have been missed. The next pass then copies all.
            (_, oldest) = await ReadVersionsAsync(source, shard, cancellationToken).ConfigureAwait(false);

            if (!everything && last!.PreviousVersion < oldest)
            {
                return changed;
            }
        }

        await SaveAsync(
            target,
            shard,
            current,
            everything ? Math.Max(oldest, current - FirstOverlap) : last!.Version,
            startedAt,
            cancellationToken).ConfigureAwait(false);

        if (everything)
        {
            CopiedEverything(logger, shard.Name, changed);
        }

        return changed;
    }

    /// <summary>How long ago the scope's shard was last copied.</summary>
    /// <returns>The age, or zero when there is no reporting database or no complete copy yet.</returns>
    public TimeSpan ReadLag()
    {
        if (!catalog.HasReportingDatabase)
        {
            return TimeSpan.Zero;
        }

        using var connection = new SqlConnection(catalog.Reporting.ConnectionString);

        var copiedAt = connection.QuerySingleOrDefault<DateTimeOffset?>(
            "SELECT CopiedAt FROM ReportingCopies WHERE ShardName = @Name;",
            new { session.Current.Name });

        return copiedAt is { } at ? timeProvider.GetUtcNow() - at : TimeSpan.Zero;
    }

    private static async Task<bool> TryLockAsync(
        SqlConnection target,
        Shard shard,
        CancellationToken cancellationToken) =>
        await target
            .ExecuteScalarAsync<int>(new CommandDefinition(
                """
                DECLARE @Result int;
                EXEC @Result = sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive',
                                             @LockOwner = 'Session', @LockTimeout = 0;
                SELECT @Result;
                """,
                new { Resource = $"ticketing-reporting-copy:{shard.Name}" },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false) >= 0;

    /// <summary>The shard's version now, and the oldest one it can still list changes from.</summary>
    private async Task<(long Current, long Oldest)> ReadVersionsAsync(
        SqlConnection source,
        Shard shard,
        CancellationToken cancellationToken)
    {
        var (current, oldest, untracked) = await source
            .QuerySingleAsync<(long?, long?, int)>(new CommandDefinition(
                """
                SELECT CHANGE_TRACKING_CURRENT_VERSION(),
                       MAX(CHANGE_TRACKING_MIN_VALID_VERSION(OBJECT_ID(t.value))),
                       COUNT(CASE WHEN CHANGE_TRACKING_MIN_VALID_VERSION(OBJECT_ID(t.value)) IS NULL
                                  THEN 1 END)
                FROM   OPENJSON(@Tables) t;
                """,
                new
                {
                    Tables = JsonSerializer.Serialize(
                        Sources.Select(table => CopiedTable.For(context.Model, table.Entity).Name)),
                },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return current is null || oldest is null || untracked > 0
            ? throw new InvalidOperationException(
                $"Shard '{shard.Name}' does not record its changes, or this login may not read them. Run "
                + "'EXEC dbo.StartChangeTracking' there and grant the login VIEW CHANGE TRACKING.")
            : (current.Value, oldest.Value);
    }

    private async Task<long> CopyAsync(
        SqlConnection source,
        SqlConnection target,
        Source table,
        long? since,
        CancellationToken cancellationToken)
    {
        var root = CopiedTable.For(context.Model, table.Entity);
        var where = table.Filter is null ? string.Empty : $"WHERE {table.Filter}";

        // Without a condition the ids are enough. Reading the rows here as well, only to see that they are
        // still there, made the copy wait for every transaction that was writing.
        var changes = table.Filter is null
            ? $"SELECT c.Id FROM CHANGETABLE(CHANGES [{root.Name}], @Since) c WHERE c.SYS_CHANGE_OPERATION <> 'D'"
            : $"""
                SELECT t.Id
                FROM   CHANGETABLE(CHANGES [{root.Name}], @Since) c
                       INNER JOIN [{root.Name}] t ON t.Id = c.Id
                {where}
                """;

        await source.ExecuteAsync(new CommandDefinition(
            """
            DROP TABLE IF EXISTS #Changed;
            CREATE TABLE #Changed (N bigint IDENTITY PRIMARY KEY, Id uniqueidentifier NOT NULL);
            """,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var changed = await source
            .ExecuteScalarAsync<long>(new CommandDefinition(
                since is null
                    ? $"""
                        INSERT INTO #Changed (Id) SELECT t.Id FROM [{root.Name}] t {where};
                        SELECT COUNT_BIG(*) FROM #Changed;
                        """
                    : $"""
                        INSERT INTO #Changed (Id)
                        {changes}
                        {(table.AlsoChanged is null ? string.Empty : $"UNION {table.AlsoChanged}")};
                        SELECT COUNT_BIG(*) FROM #Changed;
                        """,
                new { Since = since },
                commandTimeout: 0,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        for (var from = 1L; from <= changed; from += BatchSize)
        {
            // A row's owner goes first, because of the foreign keys.
            if (table.CopiesItself)
            {
                await CopyBatchAsync(
                    source, target, root, $"t.Id IN ({Batch})", from, cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var (entity, condition) in table.With)
            {
                await CopyBatchAsync(
                    source,
                    target,
                    CopiedTable.For(context.Model, entity),
                    condition,
                    from,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return changed;
    }

    private static async Task CopyBatchAsync(
        SqlConnection source,
        SqlConnection target,
        CopiedTable table,
        string condition,
        long from,
        CancellationToken cancellationToken)
    {
        await target.ExecuteAsync(new CommandDefinition(
            $"""
            DROP TABLE IF EXISTS #Incoming;
            SELECT TOP (0) {CopiedTable.List(table.Columns)} INTO #Incoming FROM [{table.Name}];
            """,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        await using (var read = source.CreateCommand())
        {
#pragma warning disable CA2100 // Every name comes from the EF Core model or this file, never from input.
            // FORCESEEK, because every condition is on an index. With the row filter for moved slices the
            // server otherwise prefers to read the whole table, and waits for whoever is writing to it.
            read.CommandText = $"""
                SELECT {CopiedTable.List(table.Columns, "t")}
                FROM   [{table.Name}] t WITH (FORCESEEK)
                WHERE  {condition};
                """;
#pragma warning restore CA2100
            read.CommandTimeout = 0;
            read.Parameters.Add("@From", SqlDbType.BigInt).Value = from;
            read.Parameters.Add("@To", SqlDbType.BigInt).Value = from + BatchSize - 1;

            await using var rows = await read
                .ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);

            using var bulk = new SqlBulkCopy(target)
            {
                DestinationTableName = "#Incoming",
                BulkCopyTimeout = 0,
            };

            foreach (var column in table.Columns)
            {
                bulk.ColumnMappings.Add(column, column);
            }

            await bulk.WriteToServerAsync(rows, cancellationToken).ConfigureAwait(false);
        }

        var values = table.Columns.Except(table.Key).ToList();
        var sameRow = string.Join(" AND ", table.Key.Select(column => $"t.[{column}] = s.[{column}]"));

        // Rows that did not change are left alone: a pass reads some of them a second time.
        var update = values.Count == 0
            ? string.Empty
            : $"""
                UPDATE t
                SET    {string.Join(", ", values.Select(column => $"[{column}] = s.[{column}]"))}
                FROM   [{table.Name}] t
                       INNER JOIN #Incoming s ON {sameRow}
                WHERE  EXISTS (SELECT {CopiedTable.List(values, "s")}
                               EXCEPT SELECT {CopiedTable.List(values, "t")});
                """;

        await target.ExecuteAsync(new CommandDefinition(
            $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            {update}

            INSERT INTO [{table.Name}] ({CopiedTable.List(table.Columns)})
            SELECT {CopiedTable.List(table.Columns, "s")}
            FROM   #Incoming s
            WHERE  NOT EXISTS (SELECT 1 FROM [{table.Name}] t WHERE {sameRow});

            COMMIT TRANSACTION;
            """,
            commandTimeout: 0,
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Records that a pass is complete.</summary>
    /// <remarks>
    /// The next pass starts where the one before this began, so every change is looked for twice. SQL Server
    /// gives a transaction its version while it commits, and does not promise that its rows can be read by
    /// the time the version can.
    /// </remarks>
    private static async Task SaveAsync(
        SqlConnection target,
        Shard shard,
        long version,
        long previousVersion,
        DateTimeOffset copiedAt,
        CancellationToken cancellationToken) =>
        await target.ExecuteAsync(new CommandDefinition(
            """
            UPDATE ReportingCopies
            SET    Version = @Version, PreviousVersion = @PreviousVersion, CopiedAt = @CopiedAt
            WHERE  ShardName = @Name;

            IF @@ROWCOUNT = 0
                INSERT INTO ReportingCopies (ShardName, Version, PreviousVersion, CopiedAt)
                VALUES (@Name, @Version, @PreviousVersion, @CopiedAt);
            """,
            new
            {
                shard.Name,
                Version = version,
                PreviousVersion = previousVersion,
                CopiedAt = copiedAt,
            },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

    [LoggerMessage(
        EventId = 1920,
        Level = LogLevel.Information,
        Message = "Copying everything from shard {Shard} to the reporting database.")]
    private static partial void CopyingEverything(ILogger logger, string shard);

    [LoggerMessage(
        EventId = 1921,
        Level = LogLevel.Information,
        Message = "The reporting database has everything from shard {Shard}: {Rows} rows.")]
    private static partial void CopiedEverything(ILogger logger, string shard, long rows);

    /// <summary>A tracked table, and what is copied when one of its rows changes.</summary>
    /// <param name="Entity">The entity stored in it.</param>
    private sealed record Source(Type Entity)
    {
        /// <summary>Whether only the control database's rows are copied.</summary>
        public bool ControlOnly { get; init; }

        /// <summary>Which rows matter, or null for all.</summary>
        public string? Filter { get; init; }

        /// <summary>A query for more ids to treat as changed.</summary>
        public string? AlsoChanged { get; init; }

        /// <summary>Whether the rows themselves are copied, or only those in <see cref="With"/>.</summary>
        public bool CopiesItself { get; init; } = true;

        /// <summary>Rows of other tables copied along, and how to find them.</summary>
        public (Type Entity, string Condition)[] With { get; init; } = [];
    }

    private sealed record Progress(long Version, long PreviousVersion);
}
