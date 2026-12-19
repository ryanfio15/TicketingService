using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddHoldExtensionAndProductHoldMinutes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // defaultValue 10, not EF's generated 0. Products that already exist have no opinion
            // about hold duration, and backfilling zero would give every one of them holds that
            // expire the instant they are placed -- the sweep would reclaim the units before the
            // buyer's next request. 10 is the documented default (Product.DefaultHoldMinutes) and
            // is also the floor the domain would accept, since zero is not a legal value.
            migrationBuilder.AddColumn<int>(
                name: "HoldMinutes",
                table: "Products",
                type: "int",
                nullable: false,
                defaultValue: 10);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ExtendedAt",
                table: "Holds",
                type: "datetimeoffset",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HoldMinutes",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "ExtendedAt",
                table: "Holds");
        }
    }
}
