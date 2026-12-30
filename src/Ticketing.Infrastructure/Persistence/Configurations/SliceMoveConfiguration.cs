using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Persistence.Configurations;

/// <summary>Moves of slices between shards (ADR 0024).</summary>
internal sealed class SliceMoveConfiguration : IEntityTypeConfiguration<SliceMove>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SliceMove> builder)
    {
        builder.ToTable("SliceMoves");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).UseIdentityColumn();
        builder.Property(m => m.SliceId).IsRequired();
        builder.Property(m => m.SourceShard).IsRequired().HasMaxLength(64);
        builder.Property(m => m.TargetShard).IsRequired().HasMaxLength(64);
        builder.Property(m => m.State).IsRequired().HasConversion<string>().HasMaxLength(16);
        builder.Property(m => m.Reason).IsRequired().HasMaxLength(200);
        builder.Property(m => m.LastError).HasMaxLength(SliceMove.MaxErrorLength);
        builder.Property(m => m.RequestedAt).IsRequired();
        builder.Property(m => m.NextAttemptAt).IsRequired();

        // A slice can be on one way at a time.
        builder.HasIndex(m => m.SliceId, "UX_SliceMoves_Open")
            .IsUnique()
            .HasFilter("[CompletedAt] IS NULL");
    }
}
