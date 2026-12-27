using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Orders;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class RefundConfiguration : IEntityTypeConfiguration<Refund>
{
    public void Configure(EntityTypeBuilder<Refund> builder)
    {
        builder.ToTable("Refunds", table => table.HasCheckConstraint(
            "CK_Refunds_Amounts",
            "[Amount] > 0 AND [Fee] >= 0"));

        TableShapes.SequenceClustered(builder);
        TableShapes.RowVersion(builder);

        builder.Property(r => r.OrganizationId).IsRequired();
        builder.Property(r => r.OrderId).IsRequired();
        builder.Property(r => r.Amount).IsRequired();
        builder.Property(r => r.Fee).IsRequired();
        builder.Property(r => r.CreatedAt).IsRequired();
        builder.Property(r => r.SettledAt);
        builder.Property(r => r.Reason).IsRequired().HasMaxLength(500);
        builder.Property(r => r.RequestedBy).IsRequired().HasMaxLength(200);
        builder.Property(r => r.FailureReason).HasMaxLength(500);

        builder.Property(r => r.Currency).IsRequired().HasMaxLength(3).IsFixedLength();

        builder.Property(r => r.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // Which admissions a refund covered. Owned rather than a separate aggregate: the rows
        // have no life apart from their refund, and nothing ever queries them independently.
        builder.OwnsMany(r => r.Tickets, tickets =>
        {
            tickets.ToTable("RefundTickets");
            tickets.WithOwner().HasForeignKey("RefundId");
            tickets.Property(t => t.TicketId).IsRequired();
            tickets.HasKey("RefundId", nameof(RefundTicket.TicketId));

            // "Which refund invalidated this ticket", asked when one fails.
            tickets.HasIndex(t => t.TicketId);
        });

        // Which payments it came out of, and when each part was returned.
        builder.OwnsMany(r => r.Payments, payments =>
        {
            payments.ToTable("RefundPayments");
            payments.WithOwner().HasForeignKey("RefundId");

            // Parts are added to a refund already saved. EF would take a key that is already set
            // for an existing row and send an UPDATE.
            payments.Property(p => p.PaymentId).IsRequired().ValueGeneratedNever();
            payments.Property(p => p.Amount).IsRequired();
            payments.Property(p => p.SettledAt);
            payments.HasKey("RefundId", nameof(RefundPayment.PaymentId));

            // The daily reconciliation reads a window of these.
            payments.HasIndex(p => p.SettledAt);
        });

        // An order's refund history.
        builder.HasIndex(r => new { r.OrganizationId, r.OrderId });

        // The finance queue: refunds the provider refused, oldest first.
        builder.HasIndex(r => new { r.Status, r.CreatedAt });
    }
}
