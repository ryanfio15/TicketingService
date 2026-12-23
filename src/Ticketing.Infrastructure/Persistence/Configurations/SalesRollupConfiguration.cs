using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Reporting;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class SalesRollupConfiguration : IEntityTypeConfiguration<SalesRollup>
{
    public void Configure(EntityTypeBuilder<SalesRollup> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("SalesRollups");

        // Rewritten in bulk by every rollup pass, so ADR 0001's insert-heavy shape.
        TableShapes.SequenceClustered(builder);

        builder.Property(r => r.OrganizationId).IsRequired();
        builder.Property(r => r.Day).IsRequired();
        builder.Property(r => r.SlotId).IsRequired();
        builder.Property(r => r.TicketTypeId).IsRequired();
        builder.Property(r => r.Currency).IsRequired().HasMaxLength(3);
        builder.Property(r => r.ComputedAt).IsRequired();

        // Every report filters on tenant and day first, and the rebuild deletes a span by exactly
        // this prefix, so one index serves both the read and the rewrite.
        builder.HasIndex(r => new { r.OrganizationId, r.Day });

        // The partner statement joins rollups to channels, and the sales report filters by
        // product; both would otherwise scan the span the first index narrowed to.
        builder.HasIndex(r => new { r.OrganizationId, r.ChannelId, r.Day });
        builder.HasIndex(r => new { r.OrganizationId, r.ProductId, r.Day });
    }
}
