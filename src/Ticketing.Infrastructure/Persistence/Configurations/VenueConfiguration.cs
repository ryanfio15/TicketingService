using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Venues;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class VenueConfiguration : IEntityTypeConfiguration<Venue>
{
    public void Configure(EntityTypeBuilder<Venue> builder)
    {
        builder.ToTable("Venues");
        TableShapes.ClusteredGuidKey(builder);
        TableShapes.RowVersion(builder);

        builder.Property(v => v.OrganizationId).IsRequired();
        builder.Property(v => v.Name).IsRequired().HasMaxLength(200);

        // IANA identifiers such as America/Argentina/ComodRivadavia are long; 64 is ample.
        builder.Property(v => v.TimeZoneId).IsRequired().HasMaxLength(64);
        builder.Property(v => v.MaxCapacity).IsRequired();

        builder.HasIndex(v => new { v.OrganizationId, v.Name });
    }
}
