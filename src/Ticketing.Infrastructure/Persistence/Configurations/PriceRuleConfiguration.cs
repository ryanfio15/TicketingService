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

        // Every quote loads a product's active rules, so this is the hot read (spec section 13).
        builder.HasIndex(r => new { r.OrganizationId, r.ProductId, r.IsActive });
    }
}
