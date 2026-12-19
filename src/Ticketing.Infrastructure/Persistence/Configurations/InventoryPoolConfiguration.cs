using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Inventory;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class InventoryPoolConfiguration : IEntityTypeConfiguration<InventoryPool>
{
    /// <summary>Name of the bounds constraint, fixed by CLAUDE.md invariant 1.</summary>
    public const string BoundsConstraint = "CK_Inventory_Bounds";

    public void Configure(EntityTypeBuilder<InventoryPool> builder)
    {
        builder.ToTable("InventoryPools", table => table.HasCheckConstraint(
            BoundsConstraint,
            "[Held] >= 0 AND [Sold] >= 0 AND [Held] + [Sold] <= [Capacity]"));

        // One pool per slot, created alongside the slot, so a 2,000-slot bulk run inserts 2,000
        // pools. As insert-heavy as Slots itself, and clustered the same way (ADR 0001).
        TableShapes.SequenceClustered(builder);

        // No rowversion, deliberately. ETag/If-Match exists so two admins editing the same form
        // do not overwrite each other. Counters are not edited from a form: they change through
        // a conditional update that already fails safely under contention, and an optimistic
        // token would turn an ordinary concurrent sale into a spurious 412.
        builder.Property(p => p.OrganizationId).IsRequired();
        builder.Property(p => p.SlotId).IsRequired();
        builder.Property(p => p.ChannelId);

        builder.Property(p => p.Capacity).IsRequired();
        builder.Property(p => p.Held).IsRequired();
        builder.Property(p => p.Sold).IsRequired();

        // Invariant 1, enforced structurally rather than by convention. EF writes these three on
        // insert and is forbidden from ever including them in an UPDATE, so no SaveChanges can
        // push a counter back to a value it read earlier. Every legitimate change goes through
        // InventoryRepository's conditional SQL, which EF does not mediate.
        IgnoreOnUpdate(builder, nameof(InventoryPool.Capacity));
        IgnoreOnUpdate(builder, nameof(InventoryPool.Held));
        IgnoreOnUpdate(builder, nameof(InventoryPool.Sold));

        // A slot has exactly one shared pool and at most one per channel. SQL Server treats two
        // NULLs as equal in a unique index, which is what is wanted here: it is precisely the
        // second shared pool that must be impossible, since a sale drawing from either of two
        // shared pools would double the slot's real capacity.
        //
        // HasFilter(null) is load-bearing, not tidying. EF Core's SQL Server provider adds
        // "WHERE [ChannelId] IS NOT NULL" to any unique index over a nullable column by default,
        // which would exempt the shared pools -- every row Phase 1 actually writes -- from the
        // uniqueness it is here to enforce. Passing null removes the filter so NULL rows are
        // compared too.
        builder
            .HasIndex(p => new { p.OrganizationId, p.SlotId, p.ChannelId })
            .IsUnique()
            .HasFilter(null);
    }

    private static void IgnoreOnUpdate(
        EntityTypeBuilder<InventoryPool> builder,
        string propertyName) =>
        builder.Property(propertyName).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
}
