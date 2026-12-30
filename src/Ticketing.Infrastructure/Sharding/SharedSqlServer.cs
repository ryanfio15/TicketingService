using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Every shard is a database in one SQL Server. For development and tests.</summary>
/// <param name="options">How big the log of a new database is.</param>
/// <param name="timeProvider">The clock.</param>
internal sealed class SharedSqlServer(
    IOptions<ShardPoolOptions> options,
    TimeProvider timeProvider) : IShardServers
{
    /// <inheritdoc />
    public async Task<bool> CreateAsync(Shard shard, CancellationToken cancellationToken)
    {
        await using var master = OpenMaster(shard, out var database);

        await RunAsync(
            master,
            """
            DECLARE @Sql nvarchar(max);

            IF DB_ID(@Database) IS NULL
            BEGIN
                SET @Sql = N'CREATE DATABASE ' + QUOTENAME(@Database);
                EXEC sp_executesql @Sql;
            END

            DECLARE @Log sysname = (SELECT name FROM sys.master_files
                                    WHERE  database_id = DB_ID(@Database) AND type = 1 AND size < @Pages);

            IF @Log IS NOT NULL
            BEGIN
                SET @Sql = N'ALTER DATABASE ' + QUOTENAME(@Database) + N' MODIFY FILE (NAME = '
                    + QUOTENAME(@Log) + N', SIZE = ' + CAST(@Pages * 8 AS nvarchar(20)) + N'KB);';
                EXEC sp_executesql @Sql;
            END
            """,
            new { Database = database, Pages = options.Value.LogMegabytes * 128 },
            cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <inheritdoc />
    public async Task<string> BackUpAsync(
        Shard shard,
        IReadOnlyList<string> tables,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tables);

        await using var master = OpenMaster(shard, out var database);

        var time = timeProvider.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var restored = $"{database}_check";

        // Left by an earlier attempt that was stopped.
        await DropAsync(master, restored, cancellationToken).ConfigureAwait(false);

        var file = await master.QuerySingleAsync<string>(new CommandDefinition(
            """
            SET NOCOUNT ON;

            DECLARE @File nvarchar(400) =
                CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(300)) + N'/' + @Name;

            BACKUP DATABASE @Database TO DISK = @File WITH INIT, CHECKSUM;

            -- Every file of the copy gets a name of its own.
            DECLARE @Sql nvarchar(max);

            SELECT @Sql = STRING_AGG(
                CAST(N'MOVE ''' + REPLACE(name, '''', '''''') + N''' TO ''' + REPLACE(
                    CAST(SERVERPROPERTY(IIF(type = 1, 'InstanceDefaultLogPath', 'InstanceDefaultDataPath'))
                        AS nvarchar(300)) + @Restored + CAST(file_id AS nvarchar(10))
                        + IIF(type = 1, N'.ldf', N'.mdf'), '''', '''''') + N'''' AS nvarchar(max)), N', ')
            FROM   sys.master_files
            WHERE  database_id = DB_ID(@Database);

            SET @Sql = N'RESTORE DATABASE ' + QUOTENAME(@Restored)
                + N' FROM DISK = @File WITH CHECKSUM, ' + @Sql;
            EXEC sp_executesql @Sql, N'@File nvarchar(400)', @File;

            SELECT @File;
            """,
            new { Database = database, Restored = restored, Name = $"{database}_{time}.bak" },
            commandTimeout: 0,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        try
        {
            await CompareAsync(master, database, restored, tables, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await DropAsync(master, restored, CancellationToken.None).ConfigureAwait(false);
        }

        return file;
    }

    /// <inheritdoc />
    public async Task RemoveAsync(Shard shard, CancellationToken cancellationToken)
    {
        await using var master = OpenMaster(shard, out var database);

        await DropAsync(master, database, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CompareAsync(
        SqlConnection master,
        string database,
        string restored,
        IReadOnlyList<string> tables,
        CancellationToken cancellationToken)
    {
        // Reads every page and checks it, which a restore does not.
        await RunAsync(
            master,
            """
            DECLARE @Sql nvarchar(max) = N'DBCC CHECKDB (' + QUOTENAME(@Restored, '''') + N') WITH NO_INFOMSGS;';
            EXEC sp_executesql @Sql;
            """,
            new { Restored = restored },
            cancellationToken).ConfigureAwait(false);

        var original = await SumAsync(master, database, tables, cancellationToken).ConfigureAwait(false);
        var copy = await SumAsync(master, restored, tables, cancellationToken).ConfigureAwait(false);
        var different = original.Except(copy).Select(row => row.Item1).ToList();

        if (different.Count > 0)
        {
            throw new InvalidOperationException(
                $"The restored backup of '{database}' differs in {string.Join(", ", different)}.");
        }
    }

    private static async Task<IReadOnlyList<(string, long, int?)>> SumAsync(
        SqlConnection master,
        string database,
        IReadOnlyList<string> tables,
        CancellationToken cancellationToken) =>
        [.. await master.QueryAsync<(string, long, int?)>(new CommandDefinition(
            string.Join("\nUNION ALL\n", tables.Select(table =>
                $"""
                SELECT '{table}', COUNT_BIG(*), CHECKSUM_AGG(BINARY_CHECKSUM(*))
                FROM   {Quote(database)}.dbo.{Quote(table)}
                """)) + ";",
            commandTimeout: 0,
            cancellationToken: cancellationToken)).ConfigureAwait(false)];

    private static Task DropAsync(SqlConnection master, string database, CancellationToken cancellationToken) =>
        RunAsync(
            master,
            """
            IF DB_ID(@Database) IS NOT NULL
            BEGIN
                DECLARE @Name nvarchar(260) = QUOTENAME(@Database), @Sql nvarchar(max);

                -- Ends the connections that are open. One that is being restored has none, and refuses.
                IF DATABASEPROPERTYEX(@Database, 'Status') = 'ONLINE'
                BEGIN
                    SET @Sql = N'ALTER DATABASE ' + @Name + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE;';
                    EXEC sp_executesql @Sql;
                END

                SET @Sql = N'DROP DATABASE ' + @Name + N';';
                EXEC sp_executesql @Sql;
            END
            """,
            new { Database = database },
            cancellationToken);

    private static async Task RunAsync(
        SqlConnection connection,
        string sql,
        object parameters,
        CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition(
            sql, parameters, commandTimeout: 0, cancellationToken: cancellationToken)).ConfigureAwait(false);

    private static string Quote(string name) => $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]";

    private static SqlConnection OpenMaster(Shard shard, out string database)
    {
        var address = new SqlConnectionStringBuilder(shard.ConnectionString);
        database = address.InitialCatalog;
        address.InitialCatalog = "master";

        return new SqlConnection(address.ConnectionString);
    }
}
