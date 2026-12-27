using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OrderLookupIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Tickets_OrganizationId_OrderId",
                table: "Tickets");

            migrationBuilder.DropIndex(
                name: "IX_Payments_OrganizationId_OrderId",
                table: "Payments");

            migrationBuilder.CreateIndex(
                name: "IX_Tickets_OrderId_OrganizationId",
                table: "Tickets",
                columns: new[] { "OrderId", "OrganizationId" });

            migrationBuilder.CreateIndex(
                name: "IX_Payments_ExchangeId",
                table: "Payments",
                column: "ExchangeId",
                filter: "[ExchangeId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Payments_OrderId_OrganizationId",
                table: "Payments",
                columns: new[] { "OrderId", "OrganizationId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Tickets_OrderId_OrganizationId",
                table: "Tickets");

            migrationBuilder.DropIndex(
                name: "IX_Payments_ExchangeId",
                table: "Payments");

            migrationBuilder.DropIndex(
                name: "IX_Payments_OrderId_OrganizationId",
                table: "Payments");

            migrationBuilder.CreateIndex(
                name: "IX_Tickets_OrganizationId_OrderId",
                table: "Tickets",
                columns: new[] { "OrganizationId", "OrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_Payments_OrganizationId_OrderId",
                table: "Payments",
                columns: new[] { "OrganizationId", "OrderId" });
        }
    }
}
