using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Reconciliation;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class ReconciliationFindingConfiguration
    : IEntityTypeConfiguration<ReconciliationFinding>
{
    public void Configure(EntityTypeBuilder<ReconciliationFinding> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ReconciliationFindings");

        // Few rows in a healthy system, so ADR 0001's configuration-table shape.
        TableShapes.ClusteredGuidKey(builder);

        builder.Property(f => f.OrganizationId).IsRequired();
        builder.Property(f => f.Fingerprint).IsRequired().HasMaxLength(200);
        builder.Property(f => f.Reference).IsRequired().HasMaxLength(200);
        builder.Property(f => f.Detail).IsRequired().HasMaxLength(1000);
        builder.Property(f => f.Currency).HasMaxLength(3);
        builder.Property(f => f.ResolvedBy).HasMaxLength(200);

        builder.Property(f => f.Kind)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // What makes re-detection an update rather than a new row every day. Without it, the list
        // Finance has to work through grows by its own length on every pass.
        builder
            .HasIndex(f => new { f.OrganizationId, f.Fingerprint })
            .IsUnique();

        // The admin read: this organization's open findings, most recently seen first.
        builder.HasIndex(f => new { f.OrganizationId, f.ResolvedAt, f.LastDetectedAt });
    }
}
