using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddInventoryPoolsAndHolds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Spec section 6 requires READ_COMMITTED_SNAPSHOT so readers never block writers:
            // without it, every availability read queues behind whichever hold currently has the
            // pool row locked, and one hot slot serialises the shoppers merely browsing it.
            //
            // Four details, each of which breaks this if omitted:
            //
            // 1. suppressTransaction, because ALTER DATABASE SET cannot run inside the
            //    transaction EF wraps a migration in. Without it the migration fails outright.
            // 2. The already-on guard, because WITH ROLLBACK IMMEDIATE terminates other sessions'
            //    in-flight transactions. Skipping the statement when the setting is already on
            //    means a re-run, or a deploy against a configured database, disrupts nobody.
            // 3. DB_ID() > 4, which skips master, tempdb, model and msdb. Altering a system
            //    database is never right, and SQL Server refuses it through CURRENT anyway, so
            //    without this guard the migration fails against any host pointed at master.
            // 4. QUOTENAME(DB_NAME()) through sp_executesql rather than the CURRENT keyword:
            //    CURRENT is rejected for system databases, and the ALTER has to be its own batch
            //    because SQL Server will not accept it inside a conditional block.
            migrationBuilder.Sql(
                """
                IF DB_ID() > 4
                   AND (SELECT is_read_committed_snapshot_on
                        FROM   sys.databases
                        WHERE  database_id = DB_ID()) = 0
                BEGIN
                    DECLARE @sql nvarchar(max) =
                        N'ALTER DATABASE ' + QUOTENAME(DB_NAME())
                        + N' SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;';
                    EXEC sp_executesql @sql;
                END
                """,
                suppressTransaction: true);

            migrationBuilder.CreateTable(
                name: "Holds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PoolId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SlotId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TicketTypeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Quantity = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Holds", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                });

            migrationBuilder.CreateTable(
                name: "InventoryPools",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SlotId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ChannelId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Capacity = table.Column<int>(type: "int", nullable: false),
                    Held = table.Column<int>(type: "int", nullable: false),
                    Sold = table.Column<int>(type: "int", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InventoryPools", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                    table.CheckConstraint("CK_Inventory_Bounds", "[Held] >= 0 AND [Sold] >= 0 AND [Held] + [Sold] <= [Capacity]");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Holds_OrganizationId_SlotId_Status",
                table: "Holds",
                columns: new[] { "OrganizationId", "SlotId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Holds_Sequence",
                table: "Holds",
                column: "Sequence",
                unique: true)
                .Annotation("SqlServer:Clustered", true);

            migrationBuilder.CreateIndex(
                name: "IX_Holds_Status_ExpiresAt",
                table: "Holds",
                columns: new[] { "Status", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_InventoryPools_OrganizationId_SlotId_ChannelId",
                table: "InventoryPools",
                columns: new[] { "OrganizationId", "SlotId", "ChannelId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_InventoryPools_Sequence",
                table: "InventoryPools",
                column: "Sequence",
                unique: true)
                .Annotation("SqlServer:Clustered", true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Holds");

            migrationBuilder.DropTable(
                name: "InventoryPools");
        }
    }
}
