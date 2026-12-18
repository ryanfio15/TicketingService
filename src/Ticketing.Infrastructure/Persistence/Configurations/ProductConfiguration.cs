using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Catalog;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class ProductConfiguration : IEntityTypeConfiguration<Product>
{
    public void Configure(EntityTypeBuilder<Product> builder)
    {
        builder.ToTable("Products");

        // Configuration table: a few thousand rows at most, so a clustered GUID key is fine
        // (ADR 0001). Slots and tickets, which are insert-heavy, use the other shape.
        TableShapes.ClusteredGuidKey(builder);
        TableShapes.RowVersion(builder);

        builder.Property(p => p.OrganizationId).IsRequired();
        builder.Property(p => p.VenueId).IsRequired();
        builder.Property(p => p.Name).IsRequired().HasMaxLength(200);
        builder.Property(p => p.Description).HasMaxLength(2000);
        builder.Property(p => p.DefaultSlotCapacity).IsRequired();

        // Stored as strings so a reordered enum cannot silently repoint existing rows, and so
        // the table is readable when someone is debugging with sqlcmd at 2am.
        builder.Property(p => p.Kind)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Property(p => p.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.HasIndex(p => new { p.OrganizationId, p.Name });

        // Listing a venue's products is the common admin read.
        builder.HasIndex(p => new { p.OrganizationId, p.VenueId, p.Status });
    }
}
