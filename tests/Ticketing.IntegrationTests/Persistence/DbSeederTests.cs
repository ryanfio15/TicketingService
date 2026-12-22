using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Organizations;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Persistence.Seeding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Persistence;

/// <summary>
/// Provisioning the single Phase 1 organization (ADR 0002). These run against the real
/// database because the behaviour under test is the interaction between the seeder and the
/// global query filter, which only exists in EF Core against a provider.
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class DbSeederTests(DatabaseFixture fixture)
{
    private static readonly DateTimeOffset SeedTime =
        new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SeedAsync_OnEmptyDatabase_ProvisionsOrganizationWithTheConfiguredId()
    {
        var organizationId = Guid.CreateVersion7();
        var seeder = CreateSeeder(organizationId, "Acme Cinemas");

        var created = await seeder.SeedAsync(TestContext.Current.CancellationToken);

        created.ShouldBeTrue();

        // Read back through a tenant-scoped context, which is the thing that was broken before
        // ADR 0002: the row must be visible to a caller whose token carries this org_id.
        await using var tenantContext = fixture.CreateContext(
            new TestTenantContext { OrganizationId = organizationId });

        var organization = await tenantContext.Organizations
            .AsNoTracking()
            .SingleOrDefaultAsync(TestContext.Current.CancellationToken);

        organization.ShouldNotBeNull();
        organization.Id.ShouldBe(organizationId);
        organization.Name.ShouldBe("Acme Cinemas");
        organization.Status.ShouldBe(OrganizationStatus.Active);
    }

    [Fact]
    public async Task SeedAsync_RunTwice_IsIdempotentAndWritesOneAuditRow()
    {
        var organizationId = Guid.CreateVersion7();
        var seeder = CreateSeeder(organizationId, "Idempotent Org");

        var first = await seeder.SeedAsync(TestContext.Current.CancellationToken);
        var second = await seeder.SeedAsync(TestContext.Current.CancellationToken);

        first.ShouldBeTrue();
        second.ShouldBeFalse();

        await using var tenantContext = fixture.CreateContext(
            new TestTenantContext { OrganizationId = organizationId });

        var organizations = await tenantContext.Organizations
            .AsNoTracking()
            .CountAsync(TestContext.Current.CancellationToken);

        organizations.ShouldBe(1);

        var auditRows = await tenantContext.AuditEntries
            .AsNoTracking()
            .Where(a => a.EntityId == organizationId.ToString())
            .ToListAsync(TestContext.Current.CancellationToken);

        auditRows.Count.ShouldBe(1);
    }

    [Fact]
    public async Task SeedAsync_WritesAnAuditRowExplainingTheOrigin()
    {
        var organizationId = Guid.CreateVersion7();
        var seeder = CreateSeeder(organizationId, "Audited Org");

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        await using var tenantContext = fixture.CreateContext(
            new TestTenantContext { OrganizationId = organizationId });

        var audit = await tenantContext.AuditEntries
            .AsNoTracking()
            .SingleAsync(a => a.EntityId == organizationId.ToString(), TestContext.Current.CancellationToken);

        audit.ActorId.ShouldBe(DbSeeder.SeederActorId);
        audit.EntityName.ShouldBe(nameof(Organization));
        audit.Action.ShouldBe("Provisioned");
        audit.OrganizationId.ShouldBe(organizationId);

        // The clock is injected, so the recorded time is exactly the fake one.
        audit.At.ShouldBe(SeedTime);
        audit.After.ShouldNotBeNull();
        audit.After.ShouldContain("Audited Org");
    }

    [Fact]
    public async Task SeedAsync_DoesNotMakeOtherTenantsRowsVisible()
    {
        // Provisioning one organization must not widen what another organization can see.
        var seeded = Guid.CreateVersion7();
        var stranger = Guid.CreateVersion7();

        await CreateSeeder(seeded, "Seeded Org").SeedAsync(TestContext.Current.CancellationToken);

        await using var strangerContext = fixture.CreateContext(
            new TestTenantContext { OrganizationId = stranger });

        var visible = await strangerContext.Organizations
            .AsNoTracking()
            .CountAsync(TestContext.Current.CancellationToken);

        visible.ShouldBe(0);
    }

    [Fact]
    public async Task SeedAsync_WithEmptyConfiguredId_ThrowsRatherThanWritingAnOrphanRow()
    {
        // An empty org id can never match a token claim, so it is a deployment fault. It must
        // fail loudly instead of writing a row nothing can reach.
        var seeder = CreateSeeder(Guid.Empty, "Nameless");

        var act = async () => await seeder.SeedAsync(TestContext.Current.CancellationToken);

        await act.ShouldThrowAsync<InvalidOperationException>();
    }

    private DbSeeder CreateSeeder(Guid organizationId, string name)
    {
        var options = new DbContextOptionsBuilder<TicketingDbContext>()
            .UseSqlServer(fixture.ConnectionString)
            .Options;

        var seedOptions = Options.Create(new SeedOptions
        {
            OrganizationId = organizationId,
            OrganizationName = name,

            // The seeder also provisions the venue the development realm's gate staff are
            // stationed at, so these must be present or options validation refuses the seed.
            VenueId = Guid.CreateVersion7(),
            VenueName = "Seeded Venue",
            VenueTimeZoneId = "America/New_York",
        });

        return new DbSeeder(
            options,
            seedOptions,
            new FakeTimeProvider(SeedTime),
            NullLogger<DbSeeder>.Instance);
    }
}
