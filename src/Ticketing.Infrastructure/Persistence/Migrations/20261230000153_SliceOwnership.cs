using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SliceOwnership : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SliceId",
                table: "WebhookDeliveries",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "SliceId",
                table: "ShardTaskReceipts",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "SliceId",
                table: "Redemptions",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "SliceId",
                table: "OutboxMessages",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "SliceId",
                table: "InboxMessages",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "SliceId",
                table: "IdempotencyRecords",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "SliceId",
                table: "AuditEntries",
                type: "int",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateTable(
                name: "SliceOwnership",
                columns: table => new
                {
                    SliceId = table.Column<int>(type: "int", nullable: false),
                    State = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SliceOwnership", x => x.SliceId);
                });

            // The slice in an id, as RoutedId.SliceOf reads it: the last four bytes of a version 8 UUID, and 1
            // for every other id. SQL Server stores the first eight bytes of a UUID in another order, which
            // puts the version in the eighth.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION dbo.SliceOf (@Id uniqueidentifier) RETURNS int WITH SCHEMABINDING AS
                BEGIN
                    RETURN CASE
                        WHEN @Id IS NULL THEN NULL
                        WHEN CAST(SUBSTRING(CAST(@Id AS binary(16)), 8, 1) AS int) & 240 <> 128 THEN 1
                        WHEN CAST(SUBSTRING(CAST(@Id AS binary(16)), 13, 4) AS int) < 1 THEN 1
                        ELSE CAST(SUBSTRING(CAST(@Id AS binary(16)), 13, 4) AS int)
                    END;
                END
                """);

            // Hides the rows of slices that are still being copied here, or that were sold from here before
            // they moved. A row filter rather than a condition in every query and job, where one forgotten
            // condition would sell or refund from an old copy (ADR 0023).
            migrationBuilder.Sql(
                """
                CREATE FUNCTION dbo.IsSliceHere (@SliceId int) RETURNS TABLE WITH SCHEMABINDING AS
                RETURN SELECT 1 AS IsHere
                       WHERE  NOT EXISTS (
                                  SELECT 1 FROM dbo.SliceOwnership o
                                  WHERE  o.SliceId = @SliceId AND o.State IN (N'Arriving', N'Moved'));
                """);

            // The calculation is repeated so that no function is called for each row.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION dbo.IsRowHere (@Id uniqueidentifier) RETURNS TABLE WITH SCHEMABINDING AS
                RETURN SELECT 1 AS IsHere
                       WHERE  NOT EXISTS (
                                  SELECT 1 FROM dbo.SliceOwnership o
                                  WHERE  o.SliceId = CAST(SUBSTRING(CAST(@Id AS binary(16)), 13, 4) AS int)
                                    AND  o.State IN (N'Arriving', N'Moved')
                                    AND  CAST(SUBSTRING(CAST(@Id AS binary(16)), 8, 1) AS int) & 240 = 128);
                """);

            // Rows of owned tables, such as OrderLines, are only read through their owner. Idempotency
            // records and received notices are looked up by key after routing, and are left out because
            // every request writes them.
            migrationBuilder.Sql(
                """
                CREATE SECURITY POLICY dbo.SlicesHere
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.Products,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.Slots,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.TicketTypes,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.PriceRules,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.InventoryPools,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.Holds,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.PromoCodeRedemptions,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.Carts,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.Orders,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.Payments,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.Refunds,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.Exchanges,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.Tickets,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.SlotCancellations,
                    ADD FILTER PREDICATE dbo.IsRowHere(Id) ON dbo.ShardTasks,
                    ADD FILTER PREDICATE dbo.IsSliceHere(SliceId) ON dbo.AuditEntries,
                    ADD FILTER PREDICATE dbo.IsSliceHere(SliceId) ON dbo.OutboxMessages,
                    ADD FILTER PREDICATE dbo.IsSliceHere(SliceId) ON dbo.ShardTaskReceipts,
                    ADD FILTER PREDICATE dbo.IsSliceHere(SliceId) ON dbo.Redemptions,
                    ADD FILTER PREDICATE dbo.IsSliceHere(SliceId) ON dbo.WebhookDeliveries
                    WITH (STATE = ON);
                """);

            // Every slice created before this belongs where its event is.
            migrationBuilder.Sql(
                """
                INSERT INTO dbo.SliceOwnership (SliceId, State, Epoch, ChangedAt)
                SELECT DISTINCT dbo.SliceOf(Id), N'Owned', 1, SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'
                FROM   dbo.Products
                WHERE  dbo.SliceOf(Id) > 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP SECURITY POLICY dbo.SlicesHere;");
            migrationBuilder.Sql("DROP FUNCTION dbo.IsRowHere, dbo.IsSliceHere, dbo.SliceOf;");

            migrationBuilder.DropTable(
                name: "SliceOwnership");

            migrationBuilder.DropColumn(
                name: "SliceId",
                table: "WebhookDeliveries");

            migrationBuilder.DropColumn(
                name: "SliceId",
                table: "ShardTaskReceipts");

            migrationBuilder.DropColumn(
                name: "SliceId",
                table: "Redemptions");

            migrationBuilder.DropColumn(
                name: "SliceId",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "SliceId",
                table: "InboxMessages");

            migrationBuilder.DropColumn(
                name: "SliceId",
                table: "IdempotencyRecords");

            migrationBuilder.DropColumn(
                name: "SliceId",
                table: "AuditEntries");
        }
    }
}
