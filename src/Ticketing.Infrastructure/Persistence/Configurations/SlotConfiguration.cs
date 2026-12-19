using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Catalog;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class SlotConfiguration : IEntityTypeConfiguration<Slot>
{
    public void Configure(EntityTypeBuilder<Slot> builder)
    {
        builder.ToTable("Slots");

        // Insert-heavy: one bulk create writes up to 2,000 rows, and a busy organization
        // generates them continuously. A clustered GUIDv7 key would split pages on every
        // insert, so the key is nonclustered over a BIGINT IDENTITY shadow column (ADR 0001).
        TableShapes.SequenceClustered(builder);
        TableShapes.RowVersion(builder);

        builder.Property(s => s.OrganizationId).IsRequired();
        builder.Property(s => s.ProductId).IsRequired();
        builder.Property(s => s.StartsAt).IsRequired();
        builder.Property(s => s.EndsAt).IsRequired();
        builder.Property(s => s.SalesCloseAt).IsRequired();
        builder.Property(s => s.SalesOpenAt);

        builder.Property(s => s.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // Serves two purposes at once, which is why there is only one index here:
        //
        // 1. Spec section 13 names Slot(ProductId, StartsAt) as a hot path. Reading one
        //    product's slots over a date range is the common admin and sales query, and this
        //    index covers it as a range seek.
        // 2. One product cannot have two occurrences starting at the same instant. Without the
        //    uniqueness, re-running a recurrence rule would silently double every slot in range.
        builder.HasIndex(s => new { s.OrganizationId, s.ProductId, s.StartsAt }).IsUnique();
    }
}
