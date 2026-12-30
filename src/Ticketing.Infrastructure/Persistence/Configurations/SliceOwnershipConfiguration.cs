using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Persistence.Configurations;

/// <summary>Which slices this shard may sell (ADR 0023).</summary>
internal sealed class SliceOwnershipConfiguration : IEntityTypeConfiguration<SliceOwnership>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SliceOwnership> builder)
    {
        builder.ToTable("SliceOwnership");
        builder.HasKey(o => o.SliceId);
        builder.Property(o => o.SliceId).ValueGeneratedNever();
        builder.Property(o => o.State).IsRequired().HasConversion<string>().HasMaxLength(16);
        builder.Property(o => o.Epoch).IsRequired();
        builder.Property(o => o.ChangedAt).IsRequired();
    }
}
