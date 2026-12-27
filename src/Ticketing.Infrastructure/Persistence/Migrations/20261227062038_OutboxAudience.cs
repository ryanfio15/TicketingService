using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ticketing.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OutboxAudience : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ChannelId",
                table: "OutboxMessages",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SlotId",
                table: "OutboxMessages",
                type: "uniqueidentifier",
                nullable: true);

            // Events already waiting were queued without an audience, which would now reach nobody.
            // Their bodies name the order or slot, so the audience can be worked out once here.
            migrationBuilder.Sql("""
                UPDATE m
                SET    m.ChannelId = o.ChannelId
                FROM   OutboxMessages m
                INNER JOIN Orders o
                    ON  o.OrganizationId = m.OrganizationId
                    AND o.Id = TRY_CONVERT(uniqueidentifier,
                        CASE WHEN ISJSON(m.Payload) = 1 THEN JSON_VALUE(m.Payload, '$.orderId') END)
                WHERE  m.WebhooksFannedOutAt IS NULL;

                UPDATE m
                SET    m.SlotId = TRY_CONVERT(uniqueidentifier, JSON_VALUE(m.Payload, '$.slotId'))
                FROM   OutboxMessages m
                WHERE  m.WebhooksFannedOutAt IS NULL
                  AND  m.Type = 'slot.cancelled'
                  AND  ISJSON(m.Payload) = 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChannelId",
                table: "OutboxMessages");

            migrationBuilder.DropColumn(
                name: "SlotId",
                table: "OutboxMessages");
        }
    }
}
