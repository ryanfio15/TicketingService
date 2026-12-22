using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OrganizationSigningKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OrganizationSigningKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KeyId = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    PublicKey = table.Column<byte[]>(type: "varbinary(256)", maxLength: 256, nullable: false),
                    PrivateKeyWrapped = table.Column<byte[]>(type: "varbinary(512)", maxLength: 512, nullable: false),
                    Nonce = table.Column<byte[]>(type: "varbinary(32)", maxLength: 32, nullable: false),
                    Tag = table.Column<byte[]>(type: "varbinary(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RetiredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationSigningKeys", x => x.Id)
                        .Annotation("SqlServer:Clustered", true);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSigningKeys_OrganizationId_RetiredAt",
                table: "OrganizationSigningKeys",
                columns: new[] { "OrganizationId", "RetiredAt" });

            migrationBuilder.CreateIndex(
                name: "UX_OrganizationSigningKeys_KeyId",
                table: "OrganizationSigningKeys",
                column: "KeyId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrganizationSigningKeys");
        }
    }
}
