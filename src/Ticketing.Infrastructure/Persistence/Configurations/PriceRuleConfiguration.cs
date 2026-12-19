using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Pricing;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class PriceRuleConfiguration : IEntityTypeConfiguration<PriceRule>
{
    public void Configure(EntityTypeBuilder<PriceRule> builder)
    {
        builder.ToTable("PriceRules");

        // Low volume: a handful per product, edited by hand (ADR 0001).
        TableShapes.ClusteredGuidKey(builder);
        TableShapes.RowVersion(builder);

        builder.Property(r => r.OrganizationId).IsRequired();
        builder.Property(r => r.ProductId).IsRequired();
        builder.Property(r => r.Label).IsRequired().HasMaxLength(PriceRule.MaxLabelLength);

        builder.Property(r => r.Stage).IsRequired().HasConversion<string>().HasMaxLength(32);
        builder.Property(r => r.Kind).IsRequired().HasConversion<string>().HasMaxLength(32);

        // decimal(19,4) by the context-wide convention, which is right here: a percentage needs
        // fractional precision (8.875%) and an amount needs money precision.
        builder.Property(r => r.Value).IsRequired();

        builder.Property(r => r.CurrencyCode).HasMaxLength(3).IsFixedLength();
        builder.Property(r => r.PromoCode).HasMaxLength(64);
        builder.Property(r => r.TotalUseLimit);
        builder.Property(r => r.PerCustomerLimit);
        builder.Property(r => r.TotalUses).IsRequired();

        // Every quote loads a product's active rules, so this is the hot read (spec section 13).
        builder.HasIndex(r => new { r.OrganizationId, r.ProductId, r.IsActive });
    }
}

internal sealed class PromoCodeRedemptionConfiguration
    : IEntityTypeConfiguration<PromoCodeRedemption>
{
    public void Configure(EntityTypeBuilder<PromoCodeRedemption> builder)
    {
        builder.ToTable("PromoCodeRedemptions");

        // One row per use of a code, so as insert-heavy as orders (ADR 0001).
        TableShapes.SequenceClustered(builder);

        builder.Property(r => r.OrganizationId).IsRequired();
        builder.Property(r => r.PriceRuleId).IsRequired();
        builder.Property(r => r.OrderId).IsRequired();
        builder.Property(r => r.Code).IsRequired().HasMaxLength(64);
        builder.Property(r => r.CustomerReference).HasMaxLength(200);
        builder.Property(r => r.RedeemedAt).IsRequired();
        builder.Property(r => r.ReturnedAt);

        // What makes consuming a use idempotent. A retried checkout consumes one use, not two,
        // and the order id is the only thing stable across those retries.
        builder.HasIndex(r => new { r.PriceRuleId, r.OrderId })
            .IsUnique()
            .HasDatabaseName("UX_PromoCodeRedemptions_Rule_Order");

        // Counting one buyer's uses, for the per-customer limit.
        builder.HasIndex(r => new { r.PriceRuleId, r.CustomerReference });
    }
}
