using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OutboxSkipUnsendableEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Events of these types are the only ones subscribers receive. The rest waited forever.
            migrationBuilder.Sql(
                """
                UPDATE OutboxMessages
                SET    WebhooksFannedOutAt = OccurredAt
                WHERE  WebhooksFannedOutAt IS NULL
                AND    Type NOT IN (N'order.confirmed', N'order.refunded', N'ticket.voided',
                                    N'ticket.exchanged', N'slot.changed', N'slot.cancelled');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to undo: the older code never sends these events either.
        }
    }
}
