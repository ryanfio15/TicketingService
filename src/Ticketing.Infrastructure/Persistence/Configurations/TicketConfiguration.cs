using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Tickets;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class TicketConfiguration : IEntityTypeConfiguration<Ticket>
{
    public void Configure(EntityTypeBuilder<Ticket> builder)
    {
        builder.ToTable("Tickets", table =>
        {
            // The redemption statement increments RedemptionCount under a
            // `RedemptionCount < MaxRedemptions` guard, so the counter can never exceed the
            // limit through that path. This constraint is the backstop for every other path --
            // a migration, a support script, a future bulk update -- in the same spirit as
            // CK_Inventory_Bounds. A ticket admitted more times than it allows is somebody
            // through a gate for free, and the table should refuse to hold that state at all.
            table.HasCheckConstraint(
                "CK_Tickets_Redemptions",
                "[RedemptionCount] >= 0 AND [RedemptionCount] <= [MaxRedemptions]");

            table.HasCheckConstraint(
                "CK_Tickets_Validity",
                "[ValidTo] > [ValidFrom]");
        });

        TableShapes.SequenceClustered(builder);
        TableShapes.RowVersion(builder);

        builder.Property(t => t.OrganizationId).IsRequired();
        builder.Property(t => t.OrderId).IsRequired();
        builder.Property(t => t.OrderLineId).IsRequired();
        builder.Property(t => t.SlotId).IsRequired();
        builder.Property(t => t.TicketTypeId).IsRequired();
        builder.Property(t => t.Version).IsRequired();
        builder.Property(t => t.RedemptionCount).IsRequired();
        builder.Property(t => t.MaxRedemptions).IsRequired();
        builder.Property(t => t.ValidFrom).IsRequired();
        builder.Property(t => t.ValidTo).IsRequired();
        builder.Property(t => t.IssuedAt).IsRequired();
        builder.Property(t => t.UpdatedAt).IsRequired();
        builder.Property(t => t.ExchangedFromTicketId);
        builder.Property(t => t.VoidReason).HasMaxLength(500);

        builder.Property(t => t.Code)
            .IsRequired()
            .HasMaxLength(TicketCode.Length)
            .IsFixedLength()
            .IsUnicode(false);

        builder.Property(t => t.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // The gate's lookup, and the uniqueness the code's whole purpose depends on. Deliberately
        // *not* scoped by organization: a scanner posts a code and nothing else, so the code has
        // to identify a ticket across the entire system before any tenant is known. Two tenants
        // sharing a code would make that lookup ambiguous, which is why this is unique globally
        // rather than per tenant.
        builder.HasIndex(t => t.Code)
            .IsUnique()
            .HasDatabaseName("UX_Tickets_Code");

        // Reading an order's tickets for delivery (GET /orders/{id}/tickets).
        builder.HasIndex(t => new { t.OrganizationId, t.OrderId });

        // The offline manifest for a slot, including its ?since= deltas.
        builder.HasIndex(t => new { t.OrganizationId, t.SlotId, t.Status });
        builder.HasIndex(t => new { t.SlotId, t.UpdatedAt });
        builder.HasIndex(t => new { t.OrganizationId, t.OrderLineId });
    }
}
