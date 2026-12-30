using Dapper;
using Microsoft.Data.SqlClient;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>The login of the API and the worker on a new shard.</summary>
internal static class SellerLogin
{
    /// <summary>Creates the login and gives it the rights to sell, or updates its password.</summary>
    /// <param name="shard">The shard, reached with administrator rights.</param>
    /// <param name="sellerPattern">The connection string the API and the worker use, or null for the same login.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the login works.</returns>
    public static async Task CreateAsync(
        Shard shard,
        string? sellerPattern,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sellerPattern))
        {
            return;
        }

        var seller = new SqlConnectionStringBuilder(
            sellerPattern.Replace(ShardPoolOptions.NamePlaceholder, shard.Name, StringComparison.Ordinal));

        if (seller.UserID == new SqlConnectionStringBuilder(shard.ConnectionString).UserID)
        {
            return;
        }

        await using var connection = new SqlConnection(shard.ConnectionString);

        // Neither ALTER nor ownership of anything: it cannot change a table, or see past the row filter.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            DECLARE @Name nvarchar(260) = QUOTENAME(@User), @Secret nvarchar(300) = N'''' + REPLACE(@Password, '''', '''''') + N'''',
                    @Sql nvarchar(max);

            SET @Sql = IIF(SUSER_ID(@User) IS NULL, N'CREATE LOGIN ', N'ALTER LOGIN ') + @Name
                + N' WITH PASSWORD = ' + @Secret + N';';
            EXEC sp_executesql @Sql;

            IF DATABASE_PRINCIPAL_ID(@User) IS NULL
            BEGIN
                SET @Sql = N'CREATE USER ' + @Name + N' FOR LOGIN ' + @Name + N';';
                EXEC sp_executesql @Sql;
            END

            SET @Sql = N'ALTER ROLE db_datareader ADD MEMBER ' + @Name + N';'
                + N'ALTER ROLE db_datawriter ADD MEMBER ' + @Name + N';'
                + N'GRANT EXECUTE, VIEW CHANGE TRACKING ON SCHEMA::dbo TO ' + @Name + N';';
            EXEC sp_executesql @Sql;
            """,
            new { User = seller.UserID, seller.Password },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }
}
