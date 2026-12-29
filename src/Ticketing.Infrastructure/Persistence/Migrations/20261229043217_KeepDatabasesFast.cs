using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KeepDatabasesFast : Migration
    {
        /// <summary>
        /// Four changes that keep a database fast once it no longer fits in memory (ADR 0018). The
        /// steps on IdempotencyRecords are written by hand: EF Core does not know its partitions, and
        /// would have lost the stored responses.
        /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Outside the transaction, and never on a system database, for the reasons given in
            // AddInventoryPoolsAndHolds.
            migrationBuilder.Sql(
                """
                IF DB_ID() > 4
                   AND (SELECT target_recovery_time_in_seconds
                        FROM   sys.databases
                        WHERE  database_id = DB_ID()) <> 0
                BEGIN
                    DECLARE @sql nvarchar(max) =
                        N'ALTER DATABASE ' + QUOTENAME(DB_NAME())
                        + N' SET TARGET_RECOVERY_TIME = 0 SECONDS;';
                    EXEC sp_executesql @sql;
                END
                """,
                suppressTransaction: true);

            migrationBuilder.DropPrimaryKey(
                name: "PK_OrderLines",
                table: "OrderLines");

            migrationBuilder.AddColumn<long>(
                name: "Sequence",
                table: "OrderLines",
                type: "bigint",
                nullable: false,
                defaultValue: 0L)
                .Annotation("SqlServer:Identity", "1, 1");

            migrationBuilder.CreateIndex(
                name: "IX_OrderLines_Sequence",
                table: "OrderLines",
                column: "Sequence",
                unique: true)
                .Annotation("SqlServer:Clustered", true);

            migrationBuilder.AddPrimaryKey(
                name: "PK_OrderLines",
                table: "OrderLines",
                column: "Id")
                .Annotation("SqlServer:Clustered", false);

            migrationBuilder.DropPrimaryKey(
                name: "PK_CartItems",
                table: "CartItems");

            migrationBuilder.AddColumn<long>(
                name: "Sequence",
                table: "CartItems",
                type: "bigint",
                nullable: false,
                defaultValue: 0L)
                .Annotation("SqlServer:Identity", "1, 1");

            migrationBuilder.CreateIndex(
                name: "IX_CartItems_Sequence",
                table: "CartItems",
                column: "Sequence",
                unique: true)
                .Annotation("SqlServer:Clustered", true);

            migrationBuilder.AddPrimaryKey(
                name: "PK_CartItems",
                table: "CartItems",
                column: "Id")
                .Annotation("SqlServer:Clustered", false);

            migrationBuilder.DropIndex(
                name: "IX_IdempotencyRecords_CreatedAt",
                table: "IdempotencyRecords");

            migrationBuilder.Sql(
                """
                CREATE INDEX IX_IdempotencyRecords_Status_CreatedAt
                ON IdempotencyRecords ([Status], CreatedAt) ON PS_IdempotencyRecords (Bucket);
                """);

            // UTF-8 first: gzip of SQL Server's two-byte text would come back unreadable in the API.
            migrationBuilder.Sql("ALTER TABLE IdempotencyRecords ADD ResponseGzip varbinary(max) NULL;");

            migrationBuilder.Sql(
                """
                UPDATE IdempotencyRecords
                SET    ResponseGzip = COMPRESS(CAST(ResponseBody
                           COLLATE Latin1_General_100_BIN2_UTF8 AS varchar(max)))
                WHERE  ResponseBody IS NOT NULL;
                """);

            migrationBuilder.Sql("ALTER TABLE IdempotencyRecords DROP COLUMN ResponseBody;");
            migrationBuilder.Sql(
                "EXEC sp_rename 'IdempotencyRecords.ResponseGzip', 'ResponseBody', 'COLUMN';");

            migrationBuilder.Sql(
                """
                ALTER INDEX IX_IdempotencyRecords_Sequence ON IdempotencyRecords
                REBUILD PARTITION = ALL WITH (DATA_COMPRESSION = ROW);
                """);

            migrationBuilder.Sql(
                """
                ALTER INDEX UX_IdempotencyRecords_Client_Key ON IdempotencyRecords
                REBUILD WITH (DATA_COMPRESSION = PAGE);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                IF DB_ID() > 4
                   AND (SELECT target_recovery_time_in_seconds
                        FROM   sys.databases
                        WHERE  database_id = DB_ID()) <> 60
                BEGIN
                    DECLARE @sql nvarchar(max) =
                        N'ALTER DATABASE ' + QUOTENAME(DB_NAME())
                        + N' SET TARGET_RECOVERY_TIME = 60 SECONDS;';
                    EXEC sp_executesql @sql;
                END
                """,
                suppressTransaction: true);

            migrationBuilder.DropPrimaryKey(
                name: "PK_OrderLines",
                table: "OrderLines");

            migrationBuilder.DropIndex(
                name: "IX_OrderLines_Sequence",
                table: "OrderLines");

            migrationBuilder.DropColumn(
                name: "Sequence",
                table: "OrderLines");

            migrationBuilder.AddPrimaryKey(
                name: "PK_OrderLines",
                table: "OrderLines",
                column: "Id");

            migrationBuilder.DropPrimaryKey(
                name: "PK_CartItems",
                table: "CartItems");

            migrationBuilder.DropIndex(
                name: "IX_CartItems_Sequence",
                table: "CartItems");

            migrationBuilder.DropColumn(
                name: "Sequence",
                table: "CartItems");

            migrationBuilder.AddPrimaryKey(
                name: "PK_CartItems",
                table: "CartItems",
                column: "Id");

            migrationBuilder.DropIndex(
                name: "IX_IdempotencyRecords_Status_CreatedAt",
                table: "IdempotencyRecords");

            migrationBuilder.Sql(
                """
                CREATE INDEX IX_IdempotencyRecords_CreatedAt
                ON IdempotencyRecords (CreatedAt) ON PS_IdempotencyRecords (Bucket);
                """);

            // SQL Server reads bytes as UTF-8 only through XML.
            migrationBuilder.Sql("ALTER TABLE IdempotencyRecords ADD ResponseText nvarchar(max) NULL;");

            migrationBuilder.Sql(
                """
                UPDATE IdempotencyRecords
                SET    ResponseText = CAST(
                           CAST('<?xml version="1.0" encoding="UTF-8"?><![CDATA[' AS varbinary(max))
                           + DECOMPRESS(ResponseBody)
                           + CAST(']]>' AS varbinary(max)) AS xml).value('.', 'nvarchar(max)')
                WHERE  ResponseBody IS NOT NULL;
                """);

            migrationBuilder.Sql("ALTER TABLE IdempotencyRecords DROP COLUMN ResponseBody;");
            migrationBuilder.Sql(
                "EXEC sp_rename 'IdempotencyRecords.ResponseText', 'ResponseBody', 'COLUMN';");

            migrationBuilder.Sql(
                """
                ALTER INDEX IX_IdempotencyRecords_Sequence ON IdempotencyRecords
                REBUILD PARTITION = ALL WITH (DATA_COMPRESSION = NONE);
                """);

            migrationBuilder.Sql(
                """
                ALTER INDEX UX_IdempotencyRecords_Client_Key ON IdempotencyRecords
                REBUILD WITH (DATA_COMPRESSION = NONE);
                """);
        }
    }
}
