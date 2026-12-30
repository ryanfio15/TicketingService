using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class WebhookDeliveryConfiguration : IEntityTypeConfiguration<WebhookDelivery>
{
    public void Configure(EntityTypeBuilder<WebhookDelivery> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("WebhookDeliveries");
        TableShapes.SliceColumn(builder);

        // Insert-heavy: one row per subscriber per event, so ADR 0001's second shape — a
        // nonclustered GUID key with a BIGINT IDENTITY carrying the clustered index.
        TableShapes.SequenceClustered(builder);

        builder.Property(d => d.OrganizationId).IsRequired();
        builder.Property(d => d.PartnerId).IsRequired();
        builder.Property(d => d.OutboxMessageId).IsRequired();
        builder.Property(d => d.EventType).IsRequired().HasMaxLength(64);
        builder.Property(d => d.Url).IsRequired().HasMaxLength(512);
        builder.Property(d => d.LastError).HasMaxLength(1000);

        builder.Property(d => d.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // The body can be any size the event needs, so it is not bounded by the project-wide
        // 256-character string convention.
        builder.Property(d => d.Payload).IsRequired().HasColumnType("nvarchar(max)");

        // EventId is a computed alias for Id and must not become a second column.
        builder.Ignore(d => d.EventId);

        // What makes the fan-out idempotent. A repeated pass over the same event is rejected here
        // rather than prevented by a check, the same arrangement the inbox uses for provider
        // events (invariant 5). The watermark on OutboxMessage only bounds the scan.
        builder
            .HasIndex(d => new { d.PartnerId, d.OutboxMessageId })
            .IsUnique();

        // Serves the dispatch job's "what is due" query, which runs continuously.
        builder.HasIndex(d => new { d.Status, d.NextAttemptAt });

        // Serves the admin's dead-letter list for one partner.
        builder.HasIndex(d => new { d.OrganizationId, d.PartnerId, d.Status, d.CreatedAt });
    }
}
