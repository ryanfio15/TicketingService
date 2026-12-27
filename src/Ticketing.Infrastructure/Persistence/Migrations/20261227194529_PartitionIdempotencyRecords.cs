using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PartitionIdempotencyRecords : Migration
    {
        /// <summary>
        /// Spreads the table over 16 partitions so that new rows do not all land on one page
        /// (ADR 0016). EF Core cannot describe partitions, so its model does not know about them.
        /// </summary>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE PARTITION FUNCTION PF_IdempotencyRecords (tinyint)
                AS RANGE LEFT FOR VALUES (0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14);
                """);

            migrationBuilder.Sql(
                """
                CREATE PARTITION SCHEME PS_IdempotencyRecords
                AS PARTITION PF_IdempotencyRecords ALL TO ([PRIMARY]);
                """);

            migrationBuilder.Sql(
                """
                ALTER TABLE IdempotencyRecords
                ADD Bucket AS CAST(ABS([Sequence] % 16) AS tinyint) PERSISTED NOT NULL;
                """);

            migrationBuilder.DropIndex(
                name: "IX_IdempotencyRecords_Sequence",
                table: "IdempotencyRecords");

            migrationBuilder.DropIndex(
                name: "IX_IdempotencyRecords_CreatedAt",
                table: "IdempotencyRecords");

            migrationBuilder.Sql(
                """
                CREATE UNIQUE CLUSTERED INDEX IX_IdempotencyRecords_Sequence
                ON IdempotencyRecords ([Sequence], Bucket) ON PS_IdempotencyRecords (Bucket);
                """);

            migrationBuilder.Sql(
                """
                CREATE INDEX IX_IdempotencyRecords_CreatedAt
                ON IdempotencyRecords (CreatedAt) ON PS_IdempotencyRecords (Bucket);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_IdempotencyRecords_Sequence",
                table: "IdempotencyRecords");

            migrationBuilder.DropIndex(
                name: "IX_IdempotencyRecords_CreatedAt",
                table: "IdempotencyRecords");

            // Named explicitly: without it, a new index follows the table's last partition scheme.
            migrationBuilder.Sql(
                """
                CREATE UNIQUE CLUSTERED INDEX IX_IdempotencyRecords_Sequence
                ON IdempotencyRecords ([Sequence]) ON [PRIMARY];
                """);

            migrationBuilder.Sql(
                """
                CREATE INDEX IX_IdempotencyRecords_CreatedAt
                ON IdempotencyRecords (CreatedAt) ON [PRIMARY];
                """);

            migrationBuilder.Sql("ALTER TABLE IdempotencyRecords DROP COLUMN Bucket;");
            migrationBuilder.Sql("DROP PARTITION SCHEME PS_IdempotencyRecords;");
            migrationBuilder.Sql("DROP PARTITION FUNCTION PF_IdempotencyRecords;");
        }
    }
}
