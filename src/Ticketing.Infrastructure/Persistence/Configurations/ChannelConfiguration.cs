using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Channels;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class ChannelConfiguration : IEntityTypeConfiguration<Channel>
{
    public void Configure(EntityTypeBuilder<Channel> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Channels");

        // A configuration table: an organization has a handful of channels, not millions, so
        // the clustered GUID key of ADR 0001's first shape is the right one.
        TableShapes.ClusteredGuidKey(builder);
        TableShapes.RowVersion(builder);

        builder.Property(c => c.OrganizationId).IsRequired();
        builder.Property(c => c.Name).IsRequired().HasMaxLength(200);
        builder.Property(c => c.Code).IsRequired().HasMaxLength(32);
        // Enums are stored as their names, as every other status column in this schema is: the
        // hand-written SQL on the hot paths compares against 'Active' and the like, and a
        // renumbering would otherwise change what stored rows mean.
        builder.Property(c => c.Type)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Property(c => c.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Property(c => c.PaymentMode)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        builder.Property(c => c.CatalogMode)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);
        builder.Property(c => c.SalesWindowOffsetMinutes).IsRequired();
        builder.Property(c => c.RateLimitTier).HasMaxLength(32);

        // The code identifies the channel in reports and partner statements, so two channels
        // sharing one would make a statement ambiguous rather than merely untidy.
        builder
            .HasIndex(c => new { c.OrganizationId, c.Code })
            .IsUnique();

        // Resolving the caller's channel happens on the cart path, which is a hot one.
        builder.HasIndex(c => new { c.OrganizationId, c.PartnerId });

        // A child table rather than a delimited column, for the reason ADR 0004 gives for roles:
        // the catalogue is queried by product, and a LIKE over packed ids breaks the first time
        // one id is a substring of another.
        builder.OwnsMany(c => c.Catalog, catalog =>
        {
            catalog.ToTable("ChannelCatalogEntries");

            // A shadow foreign key, as AppUserRole's owner is. Declaring the owner's id as a real
            // property on the entry made EF skip the insert: the entry arrived already keyed, so
            // a catalogue could be set, read back from the aggregate, and still be absent from
            // the database. ChannelPersistenceTests covers the round trip for that reason.
            catalog.WithOwner().HasForeignKey("ChannelId");
            catalog.HasKey("ChannelId", nameof(ChannelCatalogEntry.ProductId));

            // ValueGeneratedNever is load-bearing, not decoration. ProductId is a Guid and part
            // of the key, so EF's convention marks it store-generated on add, discards the id the
            // caller set and inserts a temporary one -- in practice, inserts nothing. The
            // catalogue then reads back empty from the database while looking correct in memory.
            // TableShapes.ClusteredGuidKey guards every aggregate's own key for the same reason;
            // an owned collection's key needs it too. ChannelPersistenceTests pins the round trip.
            catalog.Property(e => e.ProductId).IsRequired().ValueGeneratedNever();

            // No foreign key to Products on purpose. The entry is a grant, and archiving a
            // product must not cascade into silently rewriting what a channel was configured to
            // sell; the existence check runs when the catalogue is set, where an operator can
            // still act on the answer.
        });

        // The catalogue decides whether a basket line is allowed, so every read of a channel
        // needs it. Loading it lazily would make the cart path issue a second query per item.
        builder.Navigation(c => c.Catalog).AutoInclude();
    }
}
