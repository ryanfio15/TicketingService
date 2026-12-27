using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Messaging;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");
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

        // The dispatcher polls for undispatched messages in sequence order every second.
        // Filtered so the index stays small: dispatched rows fall out of it entirely.
        //
        // The property set must differ from the clustered index that SequenceClustered
        // created, because EF returns the same index builder for the same properties -- a
        // bare HasIndex(Sequence) here would silently turn the clustered index into this
        // filtered one.
        builder.HasIndex(nameof(OutboxMessage.DispatchedAt), TableShapes.SequenceColumn)
            .HasDatabaseName("IX_OutboxMessages_Pending")
            .HasFilter("[DispatchedAt] IS NULL");

        // The same for webhook fan-out, which looks for waiting events every couple of seconds.
        builder.HasIndex(m => new { m.Type, m.OccurredAt })
            .HasDatabaseName("IX_OutboxMessages_AwaitingFanOut")
            .HasFilter("[WebhooksFannedOutAt] IS NULL");
    }
}
