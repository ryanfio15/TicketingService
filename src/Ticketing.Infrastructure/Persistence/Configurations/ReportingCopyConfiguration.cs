using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Infrastructure.Reporting;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class ReportingCopyConfiguration : IEntityTypeConfiguration<ReportingCopy>
{
    public void Configure(EntityTypeBuilder<ReportingCopy> builder)
    {
        builder.ToTable("ReportingCopies");
        builder.HasKey(c => c.ShardName);

        builder.Property(c => c.ShardName).HasMaxLength(64);
        builder.Property(c => c.Version).IsRequired();
        builder.Property(c => c.PreviousVersion).IsRequired();
        builder.Property(c => c.CopiedAt).IsRequired();
    }
}
