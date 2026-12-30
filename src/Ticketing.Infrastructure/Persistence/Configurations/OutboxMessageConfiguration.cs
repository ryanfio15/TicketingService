using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Messaging;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");
        TableShapes.SliceColumn(builder);
        TableShapes.SequenceClustered(builder);

        builder.Property(m => m.OrganizationId).IsRequired();
        builder.Property(m => m.Type).IsRequired().HasMaxLength(200);
        builder.Property(m => m.Payload).IsRequired().HasColumnType("nvarchar(max)");
        builder.Property(m => m.OccurredAt).IsRequired();
        builder.Property(m => m.ChannelId);
        builder.Property(m => m.SlotId);
        builder.Ignore(m => m.Audience);
        builder.Property(m => m.DispatchedAt);
        builder.Property(m => m.AttemptCount).IsRequired();
        builder.Property(m => m.LastError).HasMaxLength(OutboxMessage.MaxErrorLength);

        // The worker looks for waiting events every second or two, oldest first. Each index holds
        // only the waiting rows, already in that order. In any other order SQL Server prefers to
        // read and sort the whole table, which grows with every order ever placed.
        builder.HasIndex(m => m.OccurredAt, "IX_OutboxMessages_Pending")
            .HasFilter("[DispatchedAt] IS NULL");

        builder.HasIndex(m => m.OccurredAt, "IX_OutboxMessages_AwaitingFanOut")
            .HasFilter("[WebhooksFannedOutAt] IS NULL");
    }
}
