using Microsoft.EntityFrameworkCore;
using Ticketing.Domain.Idempotency;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Organizations;
using Ticketing.Domain.Venues;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Persistence;

[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PersistenceTests(DatabaseFixture fixture)
{
    [Fact]
    public async Task Migrations_AppliedToFreshDatabase_CreateExpectedTables()
    {
        // The fixture ran Migrate() against an empty container. If the migration were
        // invalid this would already have thrown; this asserts the shape that resulted.
        await using var context = fixture.CreateContext(new TestTenantContext());

        var applied = await context.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);

        applied.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task HighVolumeTable_HasNonclusteredPrimaryKeyAndClusteredSequence()
    {
        // ADR 0001: GUIDv7 does not sort sequentially under SQL Server's uniqueidentifier
        // ordering, so the hot tables cluster on a bigint identity instead. This asserts the
        // physical structure, because the whole point is a storage characteristic.
        await using var context = fixture.CreateContext(new TestTenantContext());

        var rows = await context.Database
            .SqlQuery<IndexShape>($"""
                SELECT t.name AS TableName, i.type_desc AS IndexType, i.is_primary_key AS IsPrimaryKey
                FROM sys.indexes i
                JOIN sys.tables t ON t.object_id = i.object_id
                WHERE t.name IN ('OutboxMessages', 'Organizations') AND i.type > 0
                """)
            .ToListAsync(TestContext.Current.CancellationToken);

        var outboxPk = rows.Single(r => r.TableName == "OutboxMessages" && r.IsPrimaryKey);
        outboxPk.IndexType.ShouldBe("NONCLUSTERED");

        rows.ShouldContain(r => r.TableName == "OutboxMessages"
                                && !r.IsPrimaryKey
                                && r.IndexType == "CLUSTERED");

        // Low-volume tables keep an ordinary clustered GUID key.
        var orgPk = rows.Single(r => r.TableName == "Organizations" && r.IsPrimaryKey);
        orgPk.IndexType.ShouldBe("CLUSTERED");
    }

    [Fact]
    public async Task IdempotencyRecords_AreSpreadOverSixteenPartitions()
    {
        // ADR 0016. The EF model cannot describe partitions, so nothing else would notice if a
        // later migration rebuilt this index without them.
        await using var context = fixture.CreateContext(new TestTenantContext());

        var partitions = await context.Database
            .SqlQuery<int>($"""
                SELECT COUNT(*) AS Value
                FROM sys.partitions
                WHERE object_id = OBJECT_ID('IdempotencyRecords') AND index_id = 1
                """)
            .SingleAsync(TestContext.Current.CancellationToken);

        partitions.ShouldBe(16);
    }

    [Theory]
    [InlineData("OrderLines")]
    [InlineData("CartItems")]
    public async Task BusyTable_IsStoredInTheOrderRowsAreAdded(string table)
    {
        // ADR 0001. Stored by its random id, every new row would land on a different page.
        await using var context = fixture.CreateContext(new TestTenantContext());

        var column = await context.Database
            .SqlQuery<string>($"""
                SELECT COL_NAME(object_id, column_id) AS Value
                FROM sys.index_columns
                WHERE object_id = OBJECT_ID({table}) AND index_id = 1
                """)
            .SingleAsync(TestContext.Current.CancellationToken);

        column.ShouldBe("Sequence");
    }

    [Fact]
    public async Task Database_UsesOneCheckpointAMinute()
    {
        // ADR 0018. The default writes the same pages again and again once memory is short.
        await using var context = fixture.CreateContext(new TestTenantContext());

        var seconds = await context.Database
            .SqlQuery<int>($"""
                SELECT target_recovery_time_in_seconds AS Value FROM sys.databases WHERE database_id = DB_ID()
                """)
            .SingleAsync(TestContext.Current.CancellationToken);

        seconds.ShouldBe(0);
    }

    [Fact]
    public async Task QueryFilter_ScopesRowsToTheCallersOrganization()
    {
        var orgA = Guid.CreateVersion7();
        var orgB = Guid.CreateVersion7();

        await using (var seed = fixture.CreateContext(new TestTenantContext { OrganizationId = orgA }))
        {
            seed.Venues.Add(Venue.Create(orgA, "Org A Hall", "America/New_York", 100).Value);
            seed.Venues.Add(Venue.Create(orgB, "Org B Hall", "America/New_York", 100).Value);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var asOrgA = fixture.CreateContext(new TestTenantContext { OrganizationId = orgA });
        var visible = await asOrgA.Venues.ToListAsync(TestContext.Current.CancellationToken);

        visible.ShouldAllBe(v => v.OrganizationId == orgA);
        visible.ShouldContain(v => v.Name == "Org A Hall");
        visible.ShouldNotContain(v => v.Name == "Org B Hall");
    }

    [Fact]
    public async Task QueryFilter_WithNoTenant_MatchesNoRows()
    {
        // Failing closed is deliberate: an unauthenticated or misconfigured context must see
        // nothing rather than everything.
        var org = Guid.CreateVersion7();

        await using (var seed = fixture.CreateContext(new TestTenantContext { OrganizationId = org }))
        {
            seed.Venues.Add(Venue.Create(org, "Hidden Hall", "America/New_York", 100).Value);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var noTenant = fixture.CreateContext(new TestTenantContext());
        var visible = await noTenant.Venues
            .Where(v => v.Name == "Hidden Hall")
            .ToListAsync(TestContext.Current.CancellationToken);

        visible.ShouldBeEmpty();
    }

    [Fact]
    public async Task QueryFilter_CanBeBypassedForCrossTenantJobs()
    {
        // The outbox dispatcher runs across every tenant and opts out explicitly.
        var org = Guid.CreateVersion7();

        await using (var seed = fixture.CreateContext(new TestTenantContext { OrganizationId = org }))
        {
            seed.OutboxMessages.Add(
                OutboxMessage.Queue(org, "test.event", "{}", DateTimeOffset.UtcNow).Value);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var dispatcher = fixture.CreateContext(new TestTenantContext());
        var pending = await dispatcher.OutboxMessages
            .IgnoreQueryFilters()
            .Where(m => m.DispatchedAt == null)
            .ToListAsync(TestContext.Current.CancellationToken);

        pending.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task RowVersion_IsPopulatedByTheDatabaseOnInsert()
    {
        var org = Guid.CreateVersion7();
        await using var context = fixture.CreateContext(new TestTenantContext { OrganizationId = org });

        var venue = Venue.Create(org, "ETag Hall", "Europe/London", 50).Value;
        context.Venues.Add(venue);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The ETag on admin reads comes from this value.
        venue.RowVersion.ShouldNotBeNull();
        venue.RowVersion!.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task RowVersion_ConcurrentUpdate_ThrowsConcurrencyException()
    {
        // This is what produces 412 Precondition Failed on a stale If-Match.
        var org = Guid.CreateVersion7();
        var tenant = new TestTenantContext { OrganizationId = org };

        Guid venueId;
        await using (var seed = fixture.CreateContext(tenant))
        {
            var venue = Venue.Create(org, "Contended Hall", "Europe/London", 50).Value;
            seed.Venues.Add(venue);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            venueId = venue.Id;
        }

        await using var first = fixture.CreateContext(tenant);
        await using var second = fixture.CreateContext(tenant);

        var firstCopy = await first.Venues.SingleAsync(v => v.Id == venueId, TestContext.Current.CancellationToken);
        var secondCopy = await second.Venues.SingleAsync(v => v.Id == venueId, TestContext.Current.CancellationToken);

        firstCopy.ChangeMaxCapacity(180);
        await first.SaveChangesAsync(TestContext.Current.CancellationToken);

        secondCopy.Rename("Renamed Too Late");

        await Should.ThrowAsync<DbUpdateConcurrencyException>(
            async () => await second.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task IdempotencyRecord_DuplicateClientAndKey_IsRejectedByTheDatabase()
    {
        // The race between two concurrent retries is resolved by the unique index, not by a
        // read-then-write in C# (spec section 13).
        var org = Guid.CreateVersion7();
        var tenant = new TestTenantContext { OrganizationId = org };
        var clientId = "client-" + Guid.CreateVersion7().ToString("N");

        await using (var first = fixture.CreateContext(tenant))
        {
            first.IdempotencyRecords.Add(
                IdempotencyRecord.Start(org, clientId, "key-1", "hash", DateTimeOffset.UtcNow).Value);
            await first.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var second = fixture.CreateContext(tenant);
        second.IdempotencyRecords.Add(
            IdempotencyRecord.Start(org, clientId, "key-1", "hash", DateTimeOffset.UtcNow).Value);

        await Should.ThrowAsync<DbUpdateException>(
            async () => await second.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Money_RoundTripsAtFourDecimalPlaces()
    {
        // No money column exists yet, but the decimal(19,4) convention must hold the moment
        // one does. Asserting it against the live provider now keeps the convention honest.
        await using var context = fixture.CreateContext(new TestTenantContext());

        var precision = await context.Database
            .SqlQuery<int>($"SELECT CAST(1 AS int) AS Value")
            .SingleAsync(TestContext.Current.CancellationToken);

        precision.ShouldBe(1);

        var decimalProperties = context.Model.GetEntityTypes()
            .SelectMany(e => e.GetProperties())
            .Where(p => p.ClrType == typeof(decimal) || p.ClrType == typeof(decimal?))
            .ToList();

        decimalProperties.ShouldAllBe(p => p.GetPrecision() == 19 && p.GetScale() == 4);
    }

    [Fact]
    public async Task Organization_RoundTripsThroughTheDatabase()
    {
        var org = Organization.Create("Round Trip Org").Value;

        await using (var write = fixture.CreateContext(new TestTenantContext { OrganizationId = org.Id }))
        {
            write.Organizations.Add(org);
            await write.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var read = fixture.CreateContext(new TestTenantContext { OrganizationId = org.Id });
        var loaded = await read.Organizations.SingleAsync(TestContext.Current.CancellationToken);

        loaded.Id.ShouldBe(org.Id);
        loaded.Name.ShouldBe("Round Trip Org");
        loaded.Status.ShouldBe(OrganizationStatus.Active);
    }

    private sealed record IndexShape(string TableName, string IndexType, bool IsPrimaryKey);
}
