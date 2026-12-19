using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Orders;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class CartConfiguration : IEntityTypeConfiguration<Cart>
{
    public void Configure(EntityTypeBuilder<Cart> builder)
    {
        builder.ToTable("Carts");

        // One per shopping session, so as insert-heavy as Holds (ADR 0001).
        TableShapes.SequenceClustered(builder);
        TableShapes.RowVersion(builder);

        builder.Property(c => c.OrganizationId).IsRequired();
        builder.Property(c => c.ChannelId);
        builder.Property(c => c.CustomerReference).HasMaxLength(200);
        builder.Property(c => c.CreatedAt).IsRequired();
        builder.Property(c => c.OrderId);

        builder.Property(c => c.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.OwnsMany(c => c.Items, items =>
        {
            items.ToTable("CartItems");
            items.WithOwner().HasForeignKey("CartId");
            items.HasKey(i => i.Id);

            // The id is assigned in the domain, like every other key here. Without this EF treats
            // a Guid key as store-generated and plans the write accordingly.
            items.Property(i => i.Id).ValueGeneratedNever();

            items.Property(i => i.SlotId).IsRequired();
            items.Property(i => i.TicketTypeId).IsRequired();
            items.Property(i => i.Quantity).IsRequired();
            items.Property(i => i.HoldId).IsRequired();
            items.Property(i => i.QuotedUnitAmount).IsRequired();
            items.Property(i => i.QuotedCurrency).IsRequired().HasMaxLength(3).IsFixedLength();

            // Finding the cart that owns a hold, which the expiry path needs.
            items.HasIndex(i => i.HoldId);
        });

        // A cart is always read with its items; no view wants one without them.
        builder.Navigation(c => c.Items).AutoInclude();

        // The abandonment sweep reads open carts by age.
        builder.HasIndex(c => new { c.OrganizationId, c.Status, c.CreatedAt });
    }
}

internal sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.ToTable("Orders");
        TableShapes.SequenceClustered(builder);
        TableShapes.RowVersion(builder);

        builder.Property(o => o.OrganizationId).IsRequired();
        builder.Property(o => o.CartId).IsRequired();
        builder.Property(o => o.ChannelId);
        builder.Property(o => o.CustomerReference).HasMaxLength(200);
        builder.Property(o => o.Currency).IsRequired().HasMaxLength(3).IsFixedLength();
        builder.Property(o => o.Total).IsRequired();
        builder.Property(o => o.RefundedAmount).IsRequired();
        builder.Property(o => o.CreatedAt).IsRequired();
        builder.Property(o => o.ConfirmedAt);
        builder.Property(o => o.RequiresTaxReview).IsRequired();

        builder.Property(o => o.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.OwnsMany(o => o.Lines, lines =>
        {
            lines.ToTable("OrderLines");
            lines.WithOwner().HasForeignKey("OrderId");
            lines.HasKey(l => l.Id);
            lines.Property(l => l.Id).ValueGeneratedNever();

            lines.Property(l => l.SlotId).IsRequired();
            lines.Property(l => l.TicketTypeId).IsRequired();
            lines.Property(l => l.HoldId).IsRequired();
            lines.Property(l => l.Quantity).IsRequired();
            lines.Property(l => l.UnitPrice).IsRequired();
            lines.Property(l => l.LineTotal).IsRequired();
            lines.Property(l => l.Currency).IsRequired().HasMaxLength(3).IsFixedLength();

            // The frozen breakdown. nvarchar(max) because it is JSON of arbitrary length, and it
            // is never queried -- only read back whole, by refunds (invariant 4).
            lines.Property(l => l.Breakdown).IsRequired().HasColumnType("nvarchar(max)");

            // Reports group sales by slot and ticket type (spec section 13).
            lines.HasIndex(l => l.SlotId);
        });

        builder.Navigation(o => o.Lines).AutoInclude();

        // GET /orders?status=&from= (spec section 4), and the reconciler's search for orders left
        // pending too long.
        builder.HasIndex(o => new { o.OrganizationId, o.Status, o.CreatedAt });

        // One cart becomes at most one order, enforced rather than trusted: a second order from
        // the same cart would sell the same held units twice.
        builder.HasIndex(o => o.CartId).IsUnique();

        // The finance review queue (ADR 0005). Filtered, because the flag is rare and a full index
        // over every order would be mostly wasted pages.
        builder.HasIndex(o => new { o.OrganizationId, o.RequiresTaxReview })
            .HasFilter("[RequiresTaxReview] = 1");
    }
}
