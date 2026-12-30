using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Persistence.Configurations;

/// <summary>The list of shards, in the control database (ADR 0025).</summary>
internal sealed class ShardEntryConfiguration : IEntityTypeConfiguration<ShardEntry>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ShardEntry> builder)
    {
        builder.ToTable("Shards");
        builder.HasKey(s => s.Name);
        builder.Property(s => s.Name).IsRequired().HasMaxLength(ShardEntry.MaxNameLength);
        builder.Property(s => s.State).IsRequired().HasConversion<string>().HasMaxLength(16);
        builder.Property(s => s.RatedOrdersPerSecond).IsRequired();
        builder.Property(s => s.PlannedOrdersPerSecond).IsRequired().HasDefaultValue(0);
        builder.Property(s => s.IsConfigured).IsRequired();
        builder.Property(s => s.CreatedAt).IsRequired();
        builder.Property(s => s.ChangedAt).IsRequired();
        builder.Property(s => s.BackupPath).HasMaxLength(400);
        builder.Property(s => s.RemovalApprovedBy).HasMaxLength(200);
        builder.Property(s => s.Note).HasMaxLength(1_000);
    }
}
