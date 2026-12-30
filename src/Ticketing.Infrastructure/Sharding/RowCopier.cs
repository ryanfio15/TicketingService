using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Copies rows from one database to the same table in another.</summary>
internal static class RowCopier
{
    /// <summary>Inserts rows that are missing and updates those that differ.</summary>
    /// <param name="source">Where to read.</param>
    /// <param name="target">Where to write.</param>
    /// <param name="table">The table.</param>
    /// <param name="from">What follows <c>FROM</c> when reading, with the table as <c>t</c>.</param>
    /// <param name="parameters">Values for <paramref name="from"/> and <paramref name="around"/>.</param>
    /// <param name="unique">Columns by which a row that is already there also counts as the same row.</param>
    /// <param name="incoming">
    /// A temporary table on the target with the table's columns, empty before and after, or null to create one.
    /// </param>
    /// <param name="around">SQL to run first and last in the writing transaction.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the rows are committed.</returns>
    public static async Task CopyAsync(
        SqlConnection source,
        SqlConnection target,
        CopiedTable table,
        string from,
        IReadOnlyDictionary<string, object> parameters,
        IReadOnlyList<string> unique,
        string? incoming,
        (string First, string Last) around,
        CancellationToken cancellationToken)
    {
        if (incoming is null)
        {
            incoming = "#Incoming";
            await target.ExecuteAsync(new CommandDefinition(
                $"DROP TABLE IF EXISTS {incoming}; {Create(table, incoming)}",
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        }

        await using (var read = source.CreateCommand())
        {
#pragma warning disable CA2100 // Every name comes from the EF Core model or from constants, never from input.
            read.CommandText = $"SELECT {CopiedTable.List(table.Columns, "t")} FROM {from};";
#pragma warning restore CA2100
            read.CommandTimeout = 0;

            foreach (var (name, value) in parameters)
            {
                read.Parameters.AddWithValue(name, value);
            }

            await using var rows = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            using var bulk = new SqlBulkCopy(target)
            {
                DestinationTableName = incoming,
                BulkCopyTimeout = 0,
            };

            foreach (var column in table.Columns)
            {
                bulk.ColumnMappings.Add(column, column);
            }

            await bulk.WriteToServerAsync(rows, cancellationToken).ConfigureAwait(false);
        }

        var values = table.Columns.Except(table.Key).ToList();
        var sameRow = Same(table.Key);

        // Rows that did not change are left alone: a pass reads some of them a second time. Each one is looked up
        // by its key. Left to itself, SQL Server reads the whole table for every batch.
        var update = values.Count == 0
            ? string.Empty
            : $"""
                UPDATE t
                SET    {string.Join(", ", values.Select(column => $"[{column}] = s.[{column}]"))}
                FROM   {incoming} s
                       INNER LOOP JOIN [{table.Name}] t WITH (FORCESEEK) ON {sameRow}
                WHERE  EXISTS (SELECT {CopiedTable.List(values, "s")}
                               EXCEPT SELECT {CopiedTable.List(values, "t")});
                """;

        var alsoSame = unique.Count == 0
            ? string.Empty
            : $"AND NOT EXISTS (SELECT 1 FROM [{table.Name}] t WHERE {Same(unique)})";

        await target.ExecuteAsync(new CommandDefinition(
            $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            {around.First}

            {update}

            INSERT INTO [{table.Name}] ({CopiedTable.List(table.Columns)})
            SELECT {CopiedTable.List(table.Columns, "s")}
            FROM   {incoming} s
            WHERE  NOT EXISTS (SELECT 1 FROM [{table.Name}] t WITH (FORCESEEK) WHERE {sameRow})
            {alsoSame};

            {around.Last}

            COMMIT TRANSACTION;

            TRUNCATE TABLE {incoming};
            """,
            new DynamicParameters(parameters),
            commandTimeout: 0,
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>SQL that creates an empty temporary table for incoming rows.</summary>
    /// <param name="table">The table they are for.</param>
    /// <param name="name">The temporary table's name.</param>
    /// <returns>The statement.</returns>
    public static string Create(CopiedTable table, string name) =>
        $"SELECT TOP (0) {CopiedTable.List(table.Columns)} INTO {name} FROM [{table.Name}];";

    /// <summary>SQL that is true when <c>t</c> and <c>s</c> have the same values in some columns.</summary>
    /// <param name="columns">The columns.</param>
    /// <returns>The condition.</returns>
    public static string Same(IEnumerable<string> columns) =>
        string.Join(" AND ", columns.Select(column => $"t.[{column}] = s.[{column}]"));
}
