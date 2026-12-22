using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Catalog;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class SlotCancellationConfiguration : IEntityTypeConfiguration<SlotCancellation>
{
    public void Configure(EntityTypeBuilder<SlotCancellation> builder)
    {
        builder.ToTable("SlotCancellations", table => table.HasCheckConstraint(
            "CK_SlotCancellations_Counts",
            "[TicketCount] >= 0 AND [VoidedCount] >= 0 AND [RefundedOrderCount] >= 0 "
            + "AND [FailedRefundCount] >= 0"));

        TableShapes.SequenceClustered(builder);
        TableShapes.RowVersion(builder);

        builder.Property(c => c.OrganizationId).IsRequired();
        builder.Property(c => c.SlotId).IsRequired();
        builder.Property(c => c.Reason).IsRequired().HasMaxLength(500);
        builder.Property(c => c.RequestedBy).IsRequired().HasMaxLength(200);
        builder.Property(c => c.TicketCount).IsRequired();
        builder.Property(c => c.VoidedCount).IsRequired();
        builder.Property(c => c.RefundedOrderCount).IsRequired();
        builder.Property(c => c.FailedRefundCount).IsRequired();
        builder.Property(c => c.RequestedAt).IsRequired();
        builder.Property(c => c.CompletedAt);

        builder.Property(c => c.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // One cancellation per slot. Cancelling twice is the same cancellation, and a second row
        // would make "how far has it got" ambiguous at exactly the wrong moment.
        builder.HasIndex(c => c.SlotId)
            .IsUnique()
            .HasDatabaseName("UX_SlotCancellations_SlotId");

        // The worker's scan for unfinished clean-ups.
        builder.HasIndex(c => new { c.Status, c.RequestedAt });
    }
}
