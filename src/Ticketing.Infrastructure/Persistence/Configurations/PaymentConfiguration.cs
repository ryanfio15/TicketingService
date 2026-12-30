using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Payments;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("Payments");
        TableShapes.SequenceClustered(builder);
        TableShapes.RowVersion(builder);

        builder.Property(p => p.OrganizationId).IsRequired();
        builder.Property(p => p.OrderId).IsRequired();
        builder.Property(p => p.Provider).IsRequired().HasMaxLength(50);
        builder.Property(p => p.ProviderRef).IsRequired().HasMaxLength(200);
        builder.Property(p => p.Amount).IsRequired();
        builder.Property(p => p.RefundedAmount).IsRequired();
        builder.Property(p => p.Currency).IsRequired().HasMaxLength(3).IsFixedLength();
        builder.Property(p => p.CreatedAt).IsRequired();
        builder.Property(p => p.SettledAt);
        builder.Property(p => p.FailureReason).HasMaxLength(500);

        builder.Property(p => p.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // The webhook arrives knowing only the provider reference, so this is the lookup that
        // turns an event into an order. Unique per provider: two payments sharing a reference
        // would make that lookup ambiguous at exactly the wrong moment.
        builder.HasIndex(p => new { p.Provider, p.ProviderRef }).IsUnique();

        // Reading an order's payments. The order comes first because checkout, the webhook and the
        // worker look it up without an organization, and an index led by one scanned the table.
        builder.HasIndex(p => new { p.OrderId, p.OrganizationId });

        // The worker's lookup of an exchange's top-up. Most payments have none.
        builder.HasIndex(p => p.ExchangeId).HasFilter("[ExchangeId] IS NOT NULL");
    }
}

internal sealed class InboxMessageConfiguration : IEntityTypeConfiguration<InboxMessage>
{
    public void Configure(EntityTypeBuilder<InboxMessage> builder)
    {
        builder.ToTable("InboxMessages");
        TableShapes.SliceColumn(builder);
        TableShapes.SequenceClustered(builder);

        builder.Property(m => m.Provider).IsRequired().HasMaxLength(50);
        builder.Property(m => m.EventId).IsRequired().HasMaxLength(200);
        builder.Property(m => m.EventType).IsRequired().HasMaxLength(100);
        builder.Property(m => m.Payload).IsRequired().HasColumnType("nvarchar(max)");
        builder.Property(m => m.ReceivedAt).IsRequired();
        builder.Property(m => m.ProcessedAt);
        builder.Property(m => m.LastError).HasMaxLength(1000);

        // The deduplication guarantee. Spec section 9: "duplicates are ignored by event ID".
        // Enforced by the database rather than by a read-then-write, because a provider retrying a
        // webhook may well deliver both copies concurrently.
        builder.HasIndex(m => new { m.Provider, m.EventId })
            .IsUnique()
            .HasDatabaseName("UX_InboxMessages_Provider_EventId");
    }
}
