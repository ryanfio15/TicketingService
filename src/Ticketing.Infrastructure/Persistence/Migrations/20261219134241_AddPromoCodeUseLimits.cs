using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPromoCodeUseLimits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PerCustomerLimit",
                table: "PriceRules",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TotalUseLimit",
                table: "PriceRules",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TotalUses",
                table: "PriceRules",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "PromoCodeRedemptions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PriceRuleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CustomerReference = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    RedeemedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ReturnedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PromoCodeRedemptions", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PromoCodeRedemptions_PriceRuleId_CustomerReference",
                table: "PromoCodeRedemptions",
                columns: new[] { "PriceRuleId", "CustomerReference" });

            migrationBuilder.CreateIndex(
                name: "IX_PromoCodeRedemptions_Sequence",
                table: "PromoCodeRedemptions",
                column: "Sequence",
                unique: true)
                .Annotation("SqlServer:Clustered", true);

            migrationBuilder.CreateIndex(
                name: "UX_PromoCodeRedemptions_Rule_Order",
                table: "PromoCodeRedemptions",
                columns: new[] { "PriceRuleId", "OrderId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PromoCodeRedemptions");

            migrationBuilder.DropColumn(
                name: "PerCustomerLimit",
                table: "PriceRules");

            migrationBuilder.DropColumn(
                name: "TotalUseLimit",
                table: "PriceRules");

            migrationBuilder.DropColumn(
                name: "TotalUses",
                table: "PriceRules");
        }
    }
}
