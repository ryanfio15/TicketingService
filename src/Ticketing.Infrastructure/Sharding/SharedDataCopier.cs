using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Common;
using Ticketing.Domain.Partners;
using Ticketing.Domain.Venues;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>
/// Keeps each shard's copy of the venues, channels and partners in step with the control database
/// (docs/design/phase2-scale-out.md section 3).
/// </summary>
/// <param name="catalog">The configured shards.</param>
/// <param name="session">Which shard the current scope works on.</param>
/// <param name="context">Supplies the table and column names.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// These tables are small, change rarely and are read by nearly every sale, so each shard has its own
/// copy and a sale touches one database. They are only ever edited in the control database.
/// </para>
/// <para>
/// An edit is copied straight after it commits. A shard that cannot be reached then does not undo the
/// edit; the worker copies everything again every minute, which repairs it.
/// </para>
/// </remarks>
public sealed partial class SharedDataCopier(
    ShardCatalog catalog,
    ShardSession session,
    TicketingDbContext context,
    ILogger<SharedDataCopier> logger)
{
    /// <summary>The copied tables, and for each the child table replaced along with it.</summary>
    private static readonly (Type Entity, Type? Child)[] Tables =
    [
        (typeof(Venue), null),
        (typeof(Partner), null),
        (typeof(Channel), typeof(ChannelCatalogEntry)),
    ];

    /// <summary>Notes which shared rows the pending save will change.</summary>
    /// <returns>Their ids by type. Empty when there is nothing to copy.</returns>
    public IReadOnlyDictionary<Type, IReadOnlyList<Guid>> FindPending()
    {
        if (!catalog.IsSharded || !session.Current.IsControl)
        {
            return new Dictionary<Type, IReadOnlyList<Guid>>();
        }

        // Any change to a channel's catalogue also goes through the channel, whose own entry may be
        // unchanged, so tracked is enough. Copying a row that did not change is harmless.
        var changed = context.ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(entry => entry.Entity.GetType())
            .ToHashSet();

        return Tables
            .Where(table => changed.Contains(table.Entity)
                || (table.Child is not null && changed.Contains(table.Child)))
            .ToDictionary(
                table => table.Entity,
                table => (IReadOnlyList<Guid>)[.. context.ChangeTracker.Entries<AggregateRoot>()
                    .Where(entry => entry.Entity.GetType() == table.Entity)
                    .Select(entry => entry.Entity.Id)]);
    }

    /// <summary>Copies rows that were just saved to every other shard.</summary>
    /// <param name="saved">What <see cref="FindPending"/> found before the save.</param>
    /// <returns>A task. Failures are logged, never thrown: the edit itself has committed.</returns>
    public async Task CopySavedAsync(IReadOnlyDictionary<Type, IReadOnlyList<Guid>> saved)
    {
        if (saved.Count == 0)
        {
            return;
        }

        await Task.WhenAll(catalog.All.Where(shard => !shard.IsControl).Select(async shard =>
        {
            try
            {
                // Not the request's token. The edit is done, and a caller hanging up now should not
                // leave the shards behind until the next repair.
                await CopyAsync(shard, saved, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The edit has committed; the worker's next pass repairs the copy.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                CopyFailed(logger, shard.Name, ex);
            }
        })).ConfigureAwait(false);
    }

    /// <summary>Copies every shared row to the current scope's shard.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    public Task CopyAllAsync(CancellationToken cancellationToken) =>
        session.Current.IsControl
            ? Task.CompletedTask
            : CopyAsync(session.Current, only: null, cancellationToken);

    private async Task CopyAsync(
        Shard shard,
        IReadOnlyDictionary<Type, IReadOnlyList<Guid>>? only,
        CancellationToken cancellationToken)
    {
        await using var target = new SqlConnection(shard.ConnectionString);
        await target.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var transaction = (SqlTransaction)await target
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        // Taken before the source is read, so whichever copy goes last has also read last. Without
        // it a slow copy of an old edit could overwrite a newer one.
        await ExecuteAsync(
            target,
            transaction,
            """
            EXEC sp_getapplock @Resource = 'ticketing-shared-data', @LockMode = 'Exclusive',
                               @LockTimeout = 30000;
            """,
            cancellationToken).ConfigureAwait(false);

        foreach (var (entity, child) in Tables)
        {
            var ids = only is null ? null : only.GetValueOrDefault(entity);

            if (only is null || ids is not null)
            {
                await CopyTableAsync(target, transaction, entity, child, ids, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CopyTableAsync(
        SqlConnection target,
        SqlTransaction transaction,
        Type entity,
        Type? child,
        IReadOnlyList<Guid>? ids,
        CancellationToken cancellationToken)
    {
        var (table, columns) = Describe(entity);

        await StageAsync(
            target, transaction, table, "#Incoming", columns, "Id", ids, cancellationToken)
            .ConfigureAwait(false);

        var updates = columns.Where(column => column != "Id").ToList();

        // One statement, so two rows that swapped a unique name never collide half way.
        await ExecuteAsync(
            target,
            transaction,
            $"""
            MERGE [{table}] WITH (HOLDLOCK) AS t
            USING #Incoming AS s ON s.Id = t.Id
            WHEN MATCHED AND EXISTS (
                SELECT {List(updates, "s")} EXCEPT SELECT {List(updates, "t")})
                THEN UPDATE SET {string.Join(", ", updates.Select(c => $"[{c}] = s.[{c}]"))}
            WHEN NOT MATCHED
                THEN INSERT ({List(columns)}) VALUES ({List(columns, "s")});
            """,
            cancellationToken).ConfigureAwait(false);

        if (child is not null)
        {
            var (childTable, childColumns) = Describe(child);
            var ownerKey = $"{entity.Name}Id";

            await StageAsync(
                target, transaction, childTable, "#Children", childColumns, ownerKey, ids, cancellationToken)
                .ConfigureAwait(false);

            // Only the difference is written, so an unchanged catalogue costs sales no locks.
            await ExecuteAsync(
                target,
                transaction,
                $"""
                DELETE t FROM [{childTable}] t
                WHERE t.[{ownerKey}] IN (SELECT Id FROM #Incoming)
                  AND NOT EXISTS (SELECT {List(childColumns, "t")} INTERSECT
                                  SELECT {List(childColumns)} FROM #Children);

                INSERT INTO [{childTable}] ({List(childColumns)})
                SELECT {List(childColumns)} FROM #Children
                EXCEPT
                SELECT {List(childColumns)} FROM [{childTable}];

                DROP TABLE #Children;
                """,
                cancellationToken).ConfigureAwait(false);
        }

        await ExecuteAsync(target, transaction, "DROP TABLE #Incoming;", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Reads rows from the control database into a temporary table on the shard.</summary>
    private async Task StageAsync(
        SqlConnection target,
        SqlTransaction transaction,
        string table,
        string staging,
        IReadOnlyList<string> columns,
        string key,
        IReadOnlyList<Guid>? ids,
        CancellationToken cancellationToken)
    {
        await ExecuteAsync(
            target,
            transaction,
            $"SELECT TOP (0) {List(columns)} INTO {staging} FROM [{table}];",
            cancellationToken).ConfigureAwait(false);

        await using var source = new SqlConnection(catalog.Control.ConnectionString);
        await source.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var read = source.CreateCommand();
#pragma warning disable CA2100 // Every name comes from the EF Core model, never from input.
        read.CommandText = $"""
            SELECT {List(columns)} FROM [{table}]
            WHERE @Ids IS NULL OR [{key}] IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON(@Ids));
            """;
#pragma warning restore CA2100
        read.Parameters.Add("@Ids", SqlDbType.NVarChar, -1).Value =
            ids is null ? DBNull.Value : JsonSerializer.Serialize(ids);

        await using var rows = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        using var bulk = new SqlBulkCopy(target, SqlBulkCopyOptions.Default, transaction)
        {
            DestinationTableName = staging,
        };

        foreach (var column in columns)
        {
            bulk.ColumnMappings.Add(column, column);
        }

        await bulk.WriteToServerAsync(rows, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A table's name and the columns to copy: all but those SQL Server fills in by itself.
    /// </summary>
    private (string Table, IReadOnlyList<string> Columns) Describe(Type type)
    {
        var entity = context.Model.GetEntityTypes().Single(candidate => candidate.ClrType == type);
        var table = StoreObjectIdentifier.Create(entity, StoreObjectType.Table)
            ?? throw new InvalidOperationException($"{type.Name} is not mapped to a table.");

        return (table.Name, [.. entity.GetProperties()
            .Where(property => property.ValueGenerated == ValueGenerated.Never || property.IsKey())
            .Select(property => property.GetColumnName(table)!)]);
    }

    private static string List(IEnumerable<string> columns, string? alias = null) =>
        string.Join(", ", columns.Select(column =>
            alias is null ? $"[{column}]" : $"{alias}.[{column}]"));

    private static async Task ExecuteAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // Every name comes from the EF Core model, never from input.
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(
        EventId = 1900,
        Level = LogLevel.Warning,
        Message = "Could not copy shared data to shard {Shard}. The worker will try again.")]
    private static partial void CopyFailed(ILogger logger, string shard, Exception exception);
}
