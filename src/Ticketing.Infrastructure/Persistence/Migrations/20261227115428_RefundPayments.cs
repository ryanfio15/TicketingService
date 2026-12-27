using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RefundPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RefundPayments",
                columns: table => new
                {
                    PaymentId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RefundId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(19,4)", precision: 19, scale: 4, nullable: false),
                    SettledAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RefundPayments", x => new { x.RefundId, x.PaymentId });
                    table.ForeignKey(
                        name: "FK_RefundPayments_Refunds_RefundId",
                        column: x => x.RefundId,
                        principalTable: "Refunds",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RefundPayments_SettledAt",
                table: "RefundPayments",
                column: "SettledAt");

            // Every refund so far came out of the original sale (Purpose 1). Reconciliation now
            // reads this table, so without these rows it would report them all as unknown.
            migrationBuilder.Sql("""
                INSERT INTO RefundPayments (RefundId, PaymentId, Amount, SettledAt)
                SELECT r.Id, p.Id, r.Amount, r.SettledAt
                FROM   Refunds r
                INNER JOIN Payments p ON p.OrderId = r.OrderId AND p.Purpose = 1
                WHERE  r.Status = 'Succeeded';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RefundPayments");
        }
    }
}
