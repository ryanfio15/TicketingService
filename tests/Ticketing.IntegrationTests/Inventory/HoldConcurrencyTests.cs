using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Inventory;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Inventory;

/// <summary>
/// CLAUDE.md invariant 1: inventory changes only through one conditional SQL statement, and
/// overselling is impossible. This is M3's exit criterion.
/// </summary>
/// <remarks>
/// These run against real SQL Server with real concurrency. Nothing here is mocked, because the
/// behaviour under test <em>is</em> the database's: row locking, the <c>WHERE</c> clause's
/// atomicity and the check constraint. A test double would prove only that the test double
/// behaves.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class HoldConcurrencyTests : IAsyncLifetime
{
    private const int Capacity = 100;
    private const int Buyers = 1_000;

    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly TestTenantContext _tenant = new() { OrganizationId = Guid.CreateVersion7() };

    /// <summary>The tenant the fixture data belongs to, captured before a test switches it.</summary>
    private Guid _seededOrganizationId;

    public HoldConcurrencyTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory
        {
            TenantOverride = _tenant,
        };

        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync()
    {
        _factory.StartHost();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task PlaceHold_With1000ParallelBuyersOn100Units_Grants100AndCountersReconcile()
    {
        var (slotId, poolId, ticketTypeId) = await SeedSlotWithPoolAsync(Capacity);

        // Every task is started before any is awaited, so the contention is real rather than a
        // thousand sequential calls wearing a parallel costume.
        var attempts = Enumerable
            .Range(0, Buyers)
            .Select(_ => Task.Run(
                () => PlaceOneAsync(poolId, slotId, ticketTypeId),
                TestContext.Current.CancellationToken))
            .ToList();

        var results = await Task.WhenAll(attempts);

        var granted = results.Count(r => r is not null);

        granted.ShouldBe(
            Capacity,
            $"exactly {Capacity} of {Buyers} buyers must get a unit: fewer means the statement "
            + "refused units that existed, more means it oversold.");

        // The counters must agree with the holds that justify them. A pool showing 100 held with
        // 98 live holds is the stranded-units failure the single transaction exists to prevent.
        await using var context = _fixture.CreateContext(_tenant);

        var pool = await context.InventoryPools
            .AsNoTracking()
            .SingleAsync(p => p.Id == poolId, TestContext.Current.CancellationToken);

        pool.Held.ShouldBe(Capacity);
        pool.Sold.ShouldBe(0);
        pool.Available.ShouldBe(0);

        var activeHolds = await context.Holds
            .AsNoTracking()
            .Where(h => h.PoolId == poolId && h.Status == HoldStatus.Active)
            .ToListAsync(TestContext.Current.CancellationToken);

        activeHolds.Count.ShouldBe(Capacity);
        activeHolds.Sum(h => h.Quantity).ShouldBe(pool.Held);

        // Every granted hold id must exist. If the update committed but the insert did not, the
        // caller would hold an id for a row that was never written.
        var grantedIds = results.Where(r => r is not null).Select(r => r!.HoldId).Order().ToList();
        activeHolds.Select(h => h.Id).Order().ShouldBe(grantedIds);
    }

    [Fact]
    public async Task PlaceHold_WithParallelMultiUnitBuyers_NeverExceedsCapacity()
    {
        // Quantities that do not divide capacity evenly, so the last few units cannot satisfy
        // every remaining buyer. This is where an off-by-one in the >= comparison shows up:
        // 100 units and 3-unit baskets means 33 succeed and one unit is left unsellable.
        var (slotId, poolId, ticketTypeId) = await SeedSlotWithPoolAsync(Capacity);

        var attempts = Enumerable
            .Range(0, 200)
            .Select(_ => Task.Run(
                () => PlaceOneAsync(poolId, slotId, ticketTypeId, quantity: 3),
                TestContext.Current.CancellationToken))
            .ToList();

        var results = await Task.WhenAll(attempts);

        results.Count(r => r is not null).ShouldBe(33);

        await using var context = _fixture.CreateContext(_tenant);
        var pool = await context.InventoryPools
            .AsNoTracking()
            .SingleAsync(p => p.Id == poolId, TestContext.Current.CancellationToken);

        pool.Held.ShouldBe(99);
        pool.Available.ShouldBe(1);
    }

    [Fact]
    public async Task PlaceHold_ForAnotherTenantsSlot_TakesNothing()
    {
        // Dapper does not see EF Core's query filters, so the statement carries its own
        // OrganizationId predicate (invariant 7). Without it, a caller could hold against another
        // tenant's slot by guessing a pool id.
        var (slotId, poolId, ticketTypeId) = await SeedSlotWithPoolAsync(Capacity);

        _tenant.OrganizationId = Guid.CreateVersion7();

        var result = await PlaceOneAsync(poolId, slotId, ticketTypeId);

        result.ShouldBeNull();

        // Read back as the owning tenant to confirm nothing moved.
        await using var context = _fixture.CreateContext(
            new TestTenantContext { OrganizationId = _seededOrganizationId });

        var pool = await context.InventoryPools
            .AsNoTracking()
            .SingleAsync(p => p.Id == poolId, TestContext.Current.CancellationToken);

        pool.Held.ShouldBe(0);
    }

    [Fact]
    public async Task CheckConstraint_RejectsAnOversellWrittenDirectlyToTheTable()
    {
        // The last line of defence. Invariant 1 requires CK_Inventory_Bounds to exist so that a
        // bug in application code -- or a careless hand-written UPDATE during an incident --
        // still cannot oversell. Asserted by trying it, rather than by reading the schema, so the
        // test fails if the constraint is ever dropped or weakened.
        var (_, poolId, _) = await SeedSlotWithPoolAsync(Capacity);

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE InventoryPools SET Held = @Held WHERE Id = @Id";
        command.Parameters.AddWithValue("@Held", Capacity + 1);
        command.Parameters.AddWithValue("@Id", poolId);

        var write = async () =>
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        var error = await write.ShouldThrowAsync<SqlException>();
        error.Message.ShouldContain("CK_Inventory_Bounds");
    }

    [Fact]
    public async Task DatabaseIsConfiguredForReadCommittedSnapshot()
    {
        // Spec section 6 requires it so readers never block writers. Applied by the inventory
        // migration; asserted here because losing it degrades every availability read into a
        // queue behind the current hold, which no functional test would catch.
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME()";

        var enabled = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);

        enabled.ShouldBe(true);
    }

    private async Task<HoldPlacement?> PlaceOneAsync(
        Guid poolId,
        Guid slotId,
        Guid ticketTypeId,
        int quantity = 1)
    {
        // A scope per attempt, as a request would get, so each has its own repository and its own
        // connection from the pool.
        await using var scope = _factory.Services.CreateAsyncScope();
        var inventory = scope.ServiceProvider.GetRequiredService<IInventoryRepository>();

        var hold = Hold.Place(
            _tenant.OrganizationId,
            poolId,
            slotId,
            ticketTypeId,
            quantity,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(Hold.DefaultHoldMinutes));

        return await inventory.PlaceHoldAsync(hold.Value, TestContext.Current.CancellationToken);
    }

    private async Task<(Guid SlotId, Guid PoolId, Guid TicketTypeId)> SeedSlotWithPoolAsync(
        int capacity)
    {
        _seededOrganizationId = _tenant.OrganizationId;

        await using var context = _fixture.CreateContext(_tenant);

        var start = DateTimeOffset.UtcNow.AddDays(30);
        var slot = Slot.Create(
            _tenant.OrganizationId,
            Guid.CreateVersion7(),
            start,
            start.AddHours(2),
            null,
            start).Value;

        var pool = InventoryPool.Open(_tenant.OrganizationId, slot.Id, capacity).Value;

        context.Slots.Add(slot);
        context.InventoryPools.Add(pool);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        return (slot.Id, pool.Id, Guid.CreateVersion7());
    }
}
