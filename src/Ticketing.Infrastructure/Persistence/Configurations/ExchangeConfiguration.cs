using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Orders;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class ExchangeConfiguration : IEntityTypeConfiguration<Exchange>
{
    public void Configure(EntityTypeBuilder<Exchange> builder)
    {
        builder.ToTable("Exchanges", table => table.HasCheckConstraint(
            "CK_Exchanges_Amounts",
            "[Quantity] > 0 AND [SurrenderedValue] >= 0 AND [ReplacementValue] >= 0 AND [Fee] >= 0"));

        TableShapes.SequenceClustered(builder);
        TableShapes.RowVersion(builder);

        builder.Property(e => e.OrganizationId).IsRequired();
        builder.Property(e => e.OrderId).IsRequired();
        builder.Property(e => e.TargetSlotId).IsRequired();
        builder.Property(e => e.TargetTicketTypeId).IsRequired();
        builder.Property(e => e.HoldId).IsRequired();
        builder.Property(e => e.Quantity).IsRequired();
        builder.Property(e => e.SurrenderedValue).IsRequired();
        builder.Property(e => e.ReplacementValue).IsRequired();
        builder.Property(e => e.Fee).IsRequired();
        builder.Property(e => e.CreatedAt).IsRequired();
        builder.Property(e => e.AppliedAt);
        builder.Property(e => e.RequestedBy).IsRequired().HasMaxLength(200);
        builder.Property(e => e.CancelledReason).HasMaxLength(500);

        builder.Property(e => e.Currency).IsRequired().HasMaxLength(3).IsFixedLength();

        builder.Property(e => e.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // Difference is computed from the three stored amounts; there is no column for it.
        builder.Ignore(e => e.Difference);

        builder.OwnsMany(e => e.Surrendered, surrendered =>
        {
            surrendered.ToTable("ExchangeSurrenderedTickets");
            surrendered.WithOwner().HasForeignKey("ExchangeId");
            surrendered.Property(t => t.TicketId).IsRequired();
            surrendered.HasKey("ExchangeId", nameof(ExchangedTicket.TicketId));
            surrendered.HasIndex(t => t.TicketId);
        });

        builder.HasIndex(e => new { e.OrganizationId, e.OrderId });

        // The worker's sweep for exchanges nobody paid for, which are holding target units.
        builder.HasIndex(e => new { e.Status, e.CreatedAt });
    }
}
