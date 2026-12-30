using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Auditing;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class AuditEntryConfiguration : IEntityTypeConfiguration<AuditEntry>
{
    public void Configure(EntityTypeBuilder<AuditEntry> builder)
    {
        builder.ToTable("AuditEntries");
        TableShapes.SliceColumn(builder);
        TableShapes.SequenceClustered(builder);

        builder.Property(a => a.OrganizationId).IsRequired();
        builder.Property(a => a.ActorId).IsRequired().HasMaxLength(200);
        builder.Property(a => a.EntityName).IsRequired().HasMaxLength(100);
        builder.Property(a => a.EntityId).IsRequired().HasMaxLength(100);
        builder.Property(a => a.Action).IsRequired().HasMaxLength(100);

        // Snapshots are arbitrary JSON, so they are the one place max length is correct.
        builder.Property(a => a.Before).HasColumnType("nvarchar(max)");
        builder.Property(a => a.After).HasColumnType("nvarchar(max)");

        builder.Property(a => a.At).IsRequired();

        // Serves GET /audit?entity=&entityId= (spec section 4).
        builder.HasIndex(a => new { a.OrganizationId, a.EntityName, a.EntityId, a.At });
    }
}
