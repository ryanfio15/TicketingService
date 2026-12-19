using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Admin;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> builder)
    {
        builder.ToTable("AppUsers");

        // A few hundred rows per organization at most (ADR 0001).
        TableShapes.ClusteredGuidKey(builder);
        TableShapes.RowVersion(builder);

        builder.Property(u => u.OrganizationId).IsRequired();
        builder.Property(u => u.Subject).IsRequired().HasMaxLength(128);
        builder.Property(u => u.DisplayName).IsRequired().HasMaxLength(200);
        builder.Property(u => u.Email).HasMaxLength(256);

        builder.Property(u => u.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(32);

        // One record per provider subject per organization. The same person may legitimately
        // hold a record in two organizations, so the uniqueness is scoped to the tenant.
        builder.HasIndex(u => new { u.OrganizationId, u.Subject }).IsUnique();

        // Roles are a child table rather than a delimited column so the "last OrgAdmin" rule can
        // count administrators with an indexed query instead of a LIKE (ADR 0004).
        builder.OwnsMany(u => u.Roles, roles =>
        {
            roles.ToTable("AppUserRoles");
            roles.WithOwner().HasForeignKey("AppUserId");
            roles.Property(r => r.Name).IsRequired().HasMaxLength(64).HasColumnName("Role");
            roles.HasKey("AppUserId", "Name");
        });

        builder.Navigation(u => u.Roles).AutoInclude();
    }
}
