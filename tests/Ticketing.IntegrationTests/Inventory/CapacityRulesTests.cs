using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Inventory;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Inventory;

/// <summary>
/// Capacity rules (spec section 6): raising is always allowed, lowering is refused when units are
/// already committed, and every change is audited in the same transaction.
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class CapacityRulesTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly TestTenantContext _tenant = new() { OrganizationId = Guid.CreateVersion7() };

    public CapacityRulesTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory { TenantOverride = _tenant };
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync()
    {
        _factory.StartHost();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task SetCapacity_RaisingIt_Succeeds()
    {
        var pool = await SeedPoolAsync(capacity: 10);

        var change = await Repository().SetCapacityAsync(pool, 50, Audit(10, 50), Token);

        change.ShouldNotBeNull();
        change.Applied.ShouldBeTrue();
        change.Capacity.ShouldBe(50);
        change.Available.ShouldBe(50);
    }

    [Fact]
    public async Task SetCapacity_LoweringItAboveWhatIsCommitted_Succeeds()
    {
        var pool = await SeedPoolAsync(capacity: 100);
        await PlaceAsync(pool, quantity: 20);

        var change = await Repository().SetCapacityAsync(pool, 30, Audit(100, 30), Token);

        change!.Applied.ShouldBeTrue();
        change.Capacity.ShouldBe(30);
        change.Held.ShouldBe(20);
        change.Available.ShouldBe(10);
    }

    [Fact]
    public async Task SetCapacity_LoweringItBelowWhatIsCommitted_IsRefusedAndReportsTheCommitment()
    {
        // Refused rather than partially applied. The alternative is cancelling a confirmed sale
        // to satisfy an admin's typo, and the admin needs to see what is in the way.
        var pool = await SeedPoolAsync(capacity: 100);
        await PlaceAsync(pool, quantity: 40);

        var change = await Repository().SetCapacityAsync(pool, 10, Audit(100, 10), Token);

        change.ShouldNotBeNull();
        change.Applied.ShouldBeFalse();
        change.Capacity.ShouldBe(100, "the old capacity stands");
        change.Committed.ShouldBe(40, "the admin is told how many units are spoken for");
    }

    [Fact]
    public async Task SetCapacity_ToExactlyWhatIsCommitted_Succeeds()
    {
        // The boundary. Capacity may equal Held + Sold -- that is a sold-out slot, not an
        // invalid one -- so the comparison must be >= and not >.
        var pool = await SeedPoolAsync(capacity: 100);
        await PlaceAsync(pool, quantity: 25);

        var change = await Repository().SetCapacityAsync(pool, 25, Audit(100, 25), Token);

        change!.Applied.ShouldBeTrue();
        change.Available.ShouldBe(0);
    }

    [Fact]
    public async Task SetCapacity_WritesTheAuditRowInTheSameTransaction()
    {
        // Invariant 9. Written in the capacity statement itself, so a crash cannot leave the
        // change with no record of who made it.
        var pool = await SeedPoolAsync(capacity: 10);
        var slotId = await SlotOf(pool);

        await Repository().SetCapacityAsync(pool, 20, Audit(10, 20), Token);

        await using var context = _fixture.CreateContext(_tenant);
        var audit = await context.AuditEntries
            .AsNoTracking()
            .SingleAsync(a => a.EntityId == slotId.ToString() && a.Action == "CapacityChanged", Token);

        audit.EntityName.ShouldBe(nameof(InventoryPool));
        audit.Before.ShouldNotBeNull().ShouldContain("10");
        audit.After.ShouldNotBeNull().ShouldContain("20");
    }

    [Fact]
    public async Task SetCapacity_WhenRefused_WritesNoAuditRow()
    {
        // Nothing changed, so there is nothing to record. An audit trail full of attempts that
        // did nothing makes the entries that did matter harder to find.
        var pool = await SeedPoolAsync(capacity: 100);
        await PlaceAsync(pool, quantity: 40);
        var slotId = await SlotOf(pool);

        await Repository().SetCapacityAsync(pool, 1, Audit(100, 1), Token);

        await using var context = _fixture.CreateContext(_tenant);
        var audits = await context.AuditEntries
            .AsNoTracking()
            .CountAsync(a => a.EntityId == slotId.ToString(), Token);

        audits.ShouldBe(0);
    }

    [Fact]
    public async Task SetCapacity_RacingWithHolds_NeverLetsCommittedUnitsExceedCapacity()
    {
        // The race the conditional update exists for: an admin lowering capacity while buyers are
        // taking the last units. Whatever interleaving occurs, the check constraint's invariant
        // must hold at the end.
        var pool = await SeedPoolAsync(capacity: 100);

        var buyers = Enumerable
            .Range(0, 60)
            .Select(_ => Task.Run(async () => await PlaceAsync(pool, quantity: 1), Token));

        var shrinks = Enumerable
            .Range(0, 20)
            .Select(i => Task.Run(
                async () => await Repository().SetCapacityAsync(pool, 60 - i, Audit(100, 60 - i), Token),
                Token));

        await Task.WhenAll(buyers.Cast<Task>().Concat(shrinks));

        await using var context = _fixture.CreateContext(_tenant);
        var stored = await context.InventoryPools.AsNoTracking().SingleAsync(p => p.Id == pool, Token);

        (stored.Held + stored.Sold).ShouldBeLessThanOrEqualTo(
            stored.Capacity,
            "committed units may never exceed capacity, whatever order the operations landed in");
    }

    [Fact]
    public async Task SetCapacity_ForAnotherTenantsPool_DoesNothing()
    {
        var pool = await SeedPoolAsync(capacity: 10);
        var owner = _tenant.OrganizationId;

        _tenant.OrganizationId = Guid.CreateVersion7();
        var change = await Repository().SetCapacityAsync(pool, 999, Audit(10, 999), Token);

        change.ShouldBeNull("another tenant's pool is invisible, not merely unwritable");

        _tenant.OrganizationId = owner;
        await using var context = _fixture.CreateContext(_tenant);
        var stored = await context.InventoryPools.AsNoTracking().SingleAsync(p => p.Id == pool, Token);
        stored.Capacity.ShouldBe(10);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private AuditEntry Audit(int before, int after) => AuditEntry.Record(
        _tenant.OrganizationId,
        "test-admin",
        nameof(InventoryPool),
        _lastSlotId.ToString(),
        "CapacityChanged",
        DateTimeOffset.UtcNow,
        $$"""{"capacity":{{before}}}""",
        $$"""{"capacity":{{after}}}""").Value;

    private Guid _lastSlotId;

    private IInventoryRepository Repository() =>
        _factory.Services.CreateScope().ServiceProvider.GetRequiredService<IInventoryRepository>();

    private async Task<Guid> SlotOf(Guid poolId)
    {
        await using var context = _fixture.CreateContext(_tenant);

        return (await context.InventoryPools.AsNoTracking().SingleAsync(p => p.Id == poolId, Token)).SlotId;
    }

    private async Task<Guid> SeedPoolAsync(int capacity)
    {
        await using var context = _fixture.CreateContext(_tenant);

        var start = DateTimeOffset.UtcNow.AddDays(30);
        var slot = Slot.Create(
            _tenant.OrganizationId, Guid.CreateVersion7(), start, start.AddHours(2), null, start).Value;
        var pool = InventoryPool.Open(_tenant.OrganizationId, slot.Id, capacity).Value;

        context.Slots.Add(slot);
        context.InventoryPools.Add(pool);
        await context.SaveChangesAsync(Token);

        _lastSlotId = slot.Id;

        return pool.Id;
    }

    private async Task PlaceAsync(Guid poolId, int quantity)
    {
        var now = DateTimeOffset.UtcNow;
        var hold = Hold.Place(
            _tenant.OrganizationId,
            poolId,
            _lastSlotId,
            Guid.CreateVersion7(),
            quantity,
            now,
            now.AddMinutes(10)).Value;

        await Repository().PlaceHoldAsync(hold, Token);
    }
}
