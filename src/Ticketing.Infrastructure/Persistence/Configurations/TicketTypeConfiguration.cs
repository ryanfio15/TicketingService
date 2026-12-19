using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Catalog;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class TicketTypeConfiguration : IEntityTypeConfiguration<TicketType>
{
    public void Configure(EntityTypeBuilder<TicketType> builder)
    {
        builder.ToTable("TicketTypes");

        // A handful of rows per product, so the configuration-table shape applies (ADR 0001).
        TableShapes.ClusteredGuidKey(builder);
        TableShapes.RowVersion(builder);

        builder.Property(t => t.OrganizationId).IsRequired();
        builder.Property(t => t.ProductId).IsRequired();
        builder.Property(t => t.Code).IsRequired().HasMaxLength(32);
        builder.Property(t => t.Name).IsRequired().HasMaxLength(100);
        builder.Property(t => t.MinPerOrder).IsRequired();
        builder.Property(t => t.MaxPerOrder).IsRequired();
        builder.Property(t => t.IsActive).IsRequired();

        // Money is stored as an amount plus an ISO 4217 code rather than a complex type: two
        // explicit columns are readable in the database and need no conventions to round-trip.
        // The decimal(19,4) precision comes from the context's convention (CLAUDE.md).
        builder.Property(t => t.BasePriceAmount);
        builder.Property(t => t.BasePriceCurrency).HasMaxLength(3).IsFixedLength();

        // BasePrice recomposes the two columns above; it has no backing field to map.
        builder.Ignore(t => t.BasePrice);

        // The code identifies the ticket type to partners, so it must be unique per product.
        // Enforced here rather than only in the service: a pre-check alone loses the race
        // between two concurrent creates.
        builder.HasIndex(t => new { t.OrganizationId, t.ProductId, t.Code }).IsUnique();

        // Listing one product's ticket types is the common read, including by the publish gate.
        builder.HasIndex(t => new { t.OrganizationId, t.ProductId, t.IsActive });
    }
}
