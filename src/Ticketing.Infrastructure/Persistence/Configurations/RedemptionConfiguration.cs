using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Tickets;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class RedemptionConfiguration : IEntityTypeConfiguration<Redemption>
{
    public void Configure(EntityTypeBuilder<Redemption> builder)
    {
        builder.ToTable("Redemptions");
        TableShapes.SliceColumn(builder);
        TableShapes.SequenceClustered(builder);

        builder.Property(r => r.OrganizationId).IsRequired();
        builder.Property(r => r.TicketId);
        builder.Property(r => r.ScannedAt).IsRequired();
        builder.Property(r => r.DryRun).IsRequired();

        builder.Property(r => r.ScannedCode)
            .IsRequired()
            .HasMaxLength(Redemption.MaxScannedCodeLength);

        builder.Property(r => r.DeviceId).IsRequired().HasMaxLength(100);
        builder.Property(r => r.Gate).HasMaxLength(100);

        builder.Property(r => r.Result)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // "When and where was this first scanned", which AlreadyRedeemed has to answer.
        builder.HasIndex(r => new { r.TicketId, r.ScannedAt });

        // The gate report: every scan at a device, in order, rejections included.
        builder.HasIndex(r => new { r.OrganizationId, r.DeviceId, r.ScannedAt });
    }
}
