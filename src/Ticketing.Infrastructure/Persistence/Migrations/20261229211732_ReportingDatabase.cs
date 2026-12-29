using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReportingDatabase : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReportingCopies",
                columns: table => new
                {
                    ShardName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    PreviousVersion = table.Column<long>(type: "bigint", nullable: false),
                    CopiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportingCopies", x => x.ShardName);
                });

            // A procedure instead of doing it here: recording changes slows down every sale, and only a
            // shard with a reporting database needs it (ADR 0021). Whoever sets one up runs it once on every
            // shard, never on the reporting database. It is safe to repeat.
            migrationBuilder.Sql(
                """
                CREATE PROCEDURE dbo.StartChangeTracking AS
                BEGIN
                    SET NOCOUNT ON;

                    DECLARE @Sql nvarchar(max);

                    IF NOT EXISTS (
                        SELECT 1 FROM sys.change_tracking_databases WHERE database_id = DB_ID())
                    BEGIN
                        SET @Sql = N'ALTER DATABASE ' + QUOTENAME(DB_NAME())
                            + N' SET CHANGE_TRACKING = ON (CHANGE_RETENTION = 2 DAYS, AUTO_CLEANUP = ON);';
                        EXEC sp_executesql @Sql;
                    END

                    SET @Sql = N'';

                    SELECT @Sql += N'ALTER TABLE dbo.' + QUOTENAME(t.name) + N' ENABLE CHANGE_TRACKING;'
                    FROM   sys.tables t
                    WHERE  t.schema_id = SCHEMA_ID(N'dbo')
                      AND  t.name IN (
                               N'Venues', N'Partners', N'Channels', N'Products', N'Slots', N'Orders',
                               N'ShardTaskReceipts', N'Payments', N'Tickets', N'Refunds', N'Exchanges',
                               N'Redemptions', N'AuditEntries', N'ReconciliationFindings', N'InventoryPools')
                      AND  NOT EXISTS (
                               SELECT 1 FROM sys.change_tracking_tables c WHERE c.object_id = t.object_id);

                    EXEC sp_executesql @Sql;
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP PROCEDURE dbo.StartChangeTracking;");

            migrationBuilder.DropTable(
                name: "ReportingCopies");
        }
    }
}
