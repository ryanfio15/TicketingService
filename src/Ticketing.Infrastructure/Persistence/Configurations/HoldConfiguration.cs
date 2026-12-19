using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Inventory;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class HoldConfiguration : IEntityTypeConfiguration<Hold>
{
    public void Configure(EntityTypeBuilder<Hold> builder)
    {
        builder.ToTable("Holds");

        // The most insert-heavy table in Phase 1: every cart item writes one, and most never
        // become sales (ADR 0001).
        TableShapes.SequenceClustered(builder);

        builder.Property(h => h.OrganizationId).IsRequired();
        builder.Property(h => h.PoolId).IsRequired();
        builder.Property(h => h.SlotId).IsRequired();
        builder.Property(h => h.TicketTypeId).IsRequired();
        builder.Property(h => h.Quantity).IsRequired();
        builder.Property(h => h.CreatedAt).IsRequired();
        builder.Property(h => h.ExpiresAt).IsRequired();

        // Stored as text so an operator reading the table sees "Active", not "1". Holds are
        // never filtered by a range of statuses, so there is nothing to gain from the ordinal.
        builder.Property(h => h.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // Spec section 6 names this index for the expiry sweep: "every 15 seconds in batches of
        // 500, using an index on (Status, ExpiresAt)". Status leads because the sweep wants only
        // Active rows, and the overwhelming majority of this table will be terminal states it
        // must skip without reading.
        //
        // Deliberately not led by OrganizationId, unlike every other index here: the sweep runs
        // across all tenants, so a tenant-first index would make it scan one organization at a
        // time or not seek at all.
        builder.HasIndex(h => new { h.Status, h.ExpiresAt });

        // Reading a slot's live holds, and reconciling a pool's counters against the holds that
        // justify them.
        builder.HasIndex(h => new { h.OrganizationId, h.SlotId, h.Status });
    }
}
