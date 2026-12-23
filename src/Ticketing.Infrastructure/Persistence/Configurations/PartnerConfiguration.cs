using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Partners;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class PartnerConfiguration : IEntityTypeConfiguration<Partner>
{
    public void Configure(EntityTypeBuilder<Partner> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Partners");

        // A handful per organization (ADR 0001's configuration-table shape).
        TableShapes.ClusteredGuidKey(builder);
        TableShapes.RowVersion(builder);

        builder.Property(p => p.OrganizationId).IsRequired();
        builder.Property(p => p.LegalName).IsRequired().HasMaxLength(200);
        builder.Property(p => p.ContactEmail).IsRequired().HasMaxLength(256);
        builder.Property(p => p.ContactPhone).HasMaxLength(32);

        builder.Property(p => p.PaymentMode)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Property(p => p.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // A percentage, so two decimal places is more than the contract will ever use. The
        // project-wide decimal convention is (19,4), which is right for money and wrong here only
        // in being generous; left alone rather than special-cased.
        builder.Property(p => p.RatePercent).IsRequired();

        builder.Property(p => p.ClientId).HasMaxLength(128);
        builder.Property(p => p.WebhookUrl).HasMaxLength(512);

        // varbinary(max) rather than a bounded length: the ciphertext is nonce, tag and payload
        // packed together, and bounding it would make a longer secret fail at the database.
        builder.Property(p => p.WebhookSecretCiphertext).HasColumnType("varbinary(max)");

        // Credentials are looked up by client id when a partner token arrives and the request
        // needs the commercial record behind it.
        builder
            .HasIndex(p => new { p.OrganizationId, p.ClientId })
            .IsUnique()
            .HasFilter("[ClientId] IS NOT NULL");
    }
}
