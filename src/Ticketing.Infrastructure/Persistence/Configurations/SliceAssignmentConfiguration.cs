using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Common;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Persistence.Configurations;

/// <summary>The shard directory (docs/design/phase2-scale-out.md section 4).</summary>
internal sealed class SliceAssignmentConfiguration : IEntityTypeConfiguration<SliceAssignment>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SliceAssignment> builder)
    {
        builder.ToTable("Slices");
        builder.HasKey(s => s.Id);

        // Counts from the slice after the first, which is every id made before slices existed.
        builder.Property(s => s.Id).UseIdentityColumn(seed: RoutedId.First + 1);
        builder.Property(s => s.ShardName).HasMaxLength(64).IsRequired();
        builder.HasIndex(s => s.ShardName);
    }
}
