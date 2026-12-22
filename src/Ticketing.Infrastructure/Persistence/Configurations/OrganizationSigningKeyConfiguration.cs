using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Tickets;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class OrganizationSigningKeyConfiguration
    : IEntityTypeConfiguration<OrganizationSigningKey>
{
    public void Configure(EntityTypeBuilder<OrganizationSigningKey> builder)
    {
        builder.ToTable("OrganizationSigningKeys");
        TableShapes.ClusteredGuidKey(builder);

        builder.Property(k => k.OrganizationId).IsRequired();
        builder.Property(k => k.CreatedAt).IsRequired();
        builder.Property(k => k.RetiredAt);

        builder.Property(k => k.KeyId)
            .IsRequired()
            .HasMaxLength(32)
            .IsUnicode(false);

        builder.Property(k => k.PublicKey).IsRequired().HasMaxLength(256);
        builder.Property(k => k.PrivateKeyWrapped).IsRequired().HasMaxLength(512);
        builder.Property(k => k.Nonce).IsRequired().HasMaxLength(32);
        builder.Property(k => k.Tag).IsRequired().HasMaxLength(32);

        // IsActive is computed from RetiredAt; there is no column for it.
        builder.Ignore(k => k.IsActive);

        // A scanner resolves a key from the id inside a payload, before any tenant is known, so
        // this must be unique across the whole system rather than per organization.
        builder.HasIndex(k => k.KeyId)
            .IsUnique()
            .HasDatabaseName("UX_OrganizationSigningKeys_KeyId");

        // Finding an organization's current key at signing time.
        builder.HasIndex(k => new { k.OrganizationId, k.RetiredAt });
    }
}
