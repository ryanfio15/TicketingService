using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Inventory;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Inventory;

/// <summary>
/// The expiry sweep: lapsed holds give their units back (spec section 6).
/// </summary>
/// <remarks>
/// These exercise the repository's batched statement directly rather than the hosted service's
/// timer. The timer is a <c>PeriodicTimer</c> over an injected <c>TimeProvider</c>, so what it
/// adds over this is scheduling, not behaviour — and what can actually go wrong (a batch that
/// strands units, or one that returns the same units twice) is in the SQL.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class HoldExpirySweepTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly TestTenantContext _tenant = new() { OrganizationId = Guid.CreateVersion7() };

    public HoldExpirySweepTests(DatabaseFixture fixture)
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
    public async Task Sweep_ExpiresLapsedHoldsAndReturnsTheirUnits()
    {
        var pool = await SeedPoolAsync(capacity: 20);
        var lapsed = await PlaceAsync(pool, quantity: 3, expiresInMinutes: -1);
        var live = await PlaceAsync(pool, quantity: 2, expiresInMinutes: 10);

        await SweepUntilDrainedAsync(batchSize: 500);

        (await StatusOf(lapsed)).ShouldBe(HoldStatus.Expired);
        (await StatusOf(live)).ShouldBe(HoldStatus.Active, "a live hold must survive the sweep");

        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(2, "only the lapsed hold's units come back");
        after.Available.ShouldBe(18);
    }

    [Fact]
    public async Task Sweep_RunTwice_ReturnsEachHoldsUnitsOnlyOnce()
    {
        // Two instances of the worker will sweep concurrently in production. Re-expiring a hold
        // would credit its units a second time and let the pool oversell.
        var pool = await SeedPoolAsync(capacity: 20);
        await PlaceAsync(pool, quantity: 5, expiresInMinutes: -1);

        await SweepUntilDrainedAsync(batchSize: 500);

        var once = await ReadPoolAsync(pool);
        once.Held.ShouldBe(0);

        // The second sweep must find nothing of mine left to credit. If it re-expired the hold,
        // the units would be returned twice and the pool would claim more than it has.
        await SweepUntilDrainedAsync(batchSize: 500);

        var twice = await ReadPoolAsync(pool);
        twice.Held.ShouldBe(0);
        twice.Available.ShouldBe(20, "units must be credited once, not once per sweep");
    }

    [Fact]
    public async Task Sweep_WithConcurrentSweepers_ExpiresEachHoldExactlyOnce()
    {
        var pool = await SeedPoolAsync(capacity: 50);
        for (var i = 0; i < 10; i++)
        {
            await PlaceAsync(pool, quantity: 1, expiresInMinutes: -1);
        }

        var sweepers = Enumerable
            .Range(0, 8)
            .Select(_ => Task.Run(async () => await Repository().ExpireHoldsAsync(Now, 500, Token), Token))
            .ToList();

        await Task.WhenAll(sweepers);

        // Credited exactly once each: 50 capacity, 10 single-unit holds, so a hold expired twice
        // would push Available above capacity and trip the bounds constraint or corrupt the count.
        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(0);
        after.Available.ShouldBe(50);
    }

    [Fact]
    public async Task Sweep_HonoursTheBatchSize()
    {
        // Batching is what stops one pass locking the table while every buyer waits.
        var pool = await SeedPoolAsync(capacity: 50);
        for (var i = 0; i < 7; i++)
        {
            await PlaceAsync(pool, quantity: 1, expiresInMinutes: -1);
        }

        var passes = new List<int>();
        for (var i = 0; i < 20; i++)
        {
            var expired = await Repository().ExpireHoldsAsync(Now, batchSize: 3, Token);
            passes.Add(expired);

            if (expired == 0)
            {
                break;
            }
        }

        passes.ShouldAllBe(count => count <= 3, "no pass may exceed the batch size");
        passes.Count.ShouldBeGreaterThan(1, "seven holds cannot be cleared in one batch of three");

        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(0, "repeated passes must eventually clear the backlog");
    }

    [Fact]
    public async Task Sweep_WithSeveralHoldsOnOnePool_ReturnsEveryHoldsUnits()
    {
        // The aggregation case. A naive join against the expired rows would update the pool once
        // per statement rather than once per hold, silently stranding all but one hold's units.
        // The sweep covers every tenant, so holds left by other tests go first or they are counted.
        await SweepUntilDrainedAsync(batchSize: 500);

        var pool = await SeedPoolAsync(capacity: 30);
        await PlaceAsync(pool, quantity: 4, expiresInMinutes: -1);
        await PlaceAsync(pool, quantity: 5, expiresInMinutes: -1);
        await PlaceAsync(pool, quantity: 6, expiresInMinutes: -1);

        var before = await ReadPoolAsync(pool);
        before.Held.ShouldBe(15);

        (await Repository().ExpireHoldsAsync(Now, 500, Token)).ShouldBe(3);

        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(0, "all three holds' units must come back, not just one");
        after.Available.ShouldBe(30);
    }

    [Fact]
    public async Task Sweep_WhileAnotherPoolIsBusy_KeepsNoPoolLocked()
    {
        // In a rush there is a queue for every pool. A sweep that waits in one must not keep the others.
        await SweepUntilDrainedAsync(batchSize: 500);
        var (free, busy) = (await SeedPoolAsync(capacity: 10), await SeedPoolAsync(capacity: 10));
        await PlaceAsync(free, quantity: 2, expiresInMinutes: -2);
        await PlaceAsync(busy, quantity: 3, expiresInMinutes: -1);

        await using var buyer = _fixture.CreateContext(_tenant);
        await using var purchase = await buyer.Database.BeginTransactionAsync(Token);
        await buyer.Database.ExecuteSqlAsync(
            $"UPDATE InventoryPools SET Sold = Sold + 1 WHERE Id = {busy}", Token);

        var sweep = Repository().ExpireHoldsAsync(Now, 500, Token);

        for (var look = 0; look < 200 && (await ReadPoolAsync(free)).Held > 0; look++)
        {
            await Task.Delay(50, Token);
        }

        (await ReadPoolAsync(free)).Held.ShouldBe(0, "its units came back while the sweep waits for the other pool");
        sweep.IsCompleted.ShouldBeFalse("the other pool is still being sold from");

        await purchase.CommitAsync(Token);
        (await sweep).ShouldBe(2);
        (await ReadPoolAsync(busy)).Held.ShouldBe(0);
    }

    [Fact]
    public async Task Sweep_WhenAHoldIsPaidMeanwhile_LeavesItsUnitsSold()
    {
        // The sweep lists the holds first. One that is paid while it waits for another pool must stay sold.
        await SweepUntilDrainedAsync(batchSize: 500);
        var (busy, paid) = (await SeedPoolAsync(capacity: 10), await SeedPoolAsync(capacity: 10));
        await PlaceAsync(busy, quantity: 3, expiresInMinutes: -2);
        var hold = await PlaceAsync(paid, quantity: 2, expiresInMinutes: -1);

        await using var buyer = _fixture.CreateContext(_tenant);
        await using var purchase = await buyer.Database.BeginTransactionAsync(Token);
        await buyer.Database.ExecuteSqlAsync(
            $"UPDATE InventoryPools SET Sold = Sold + 1 WHERE Id = {busy}", Token);

        var sweep = Repository().ExpireHoldsAsync(Now, 500, Token);
        var isWaiting = false;

        for (var look = 0; look < 200 && !isWaiting; look++)
        {
            await Task.Delay(50, Token);
            isWaiting = await buyer.Database.SqlQuery<int>(
                $"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID")
                .SingleAsync(Token) > 0;
        }

        isWaiting.ShouldBeTrue("the sweep has its list and waits for the first pool");

        await using (var other = _fixture.CreateContext(_tenant))
        {
            await other.Database.ExecuteSqlAsync(
                $"""
                UPDATE Holds SET Status = 'Converted' WHERE Id = {hold};
                UPDATE InventoryPools SET Held = Held - 2, Sold = Sold + 2 WHERE Id = {paid};
                """,
                Token);
        }

        await purchase.CommitAsync(Token);

        (await sweep).ShouldBe(1);
        (await StatusOf(hold)).ShouldBe(HoldStatus.Converted);
        var after = await ReadPoolAsync(paid);
        (after.Held, after.Sold).ShouldBe((0, 2));
    }

    [Fact]
    public async Task Sweep_CrossesTenants()
    {
        // Expiry is nobody's request, so the statement deliberately omits the organization
        // predicate every other statement carries. A tenant-scoped sweep would leave units held
        // forever in every organization the worker happened not to be acting for -- which, having
        // no tenant at all, would be all of them.
        var first = await SeedPoolAsync(capacity: 10);
        await PlaceAsync(first, quantity: 2, expiresInMinutes: -1);

        var firstOrg = _tenant.OrganizationId;
        _tenant.OrganizationId = Guid.CreateVersion7();

        var second = await SeedPoolAsync(capacity: 10);
        await PlaceAsync(second, quantity: 3, expiresInMinutes: -1);

        await SweepUntilDrainedAsync(batchSize: 500);

        (await ReadPoolAsync(second)).Held.ShouldBe(0);

        _tenant.OrganizationId = firstOrg;
        (await ReadPoolAsync(first)).Held.ShouldBe(0);
    }

    [Fact]
    public async Task Sweep_DoesNotTouchAHoldExpiringExactlyNow_UntilThatInstantPasses()
    {
        // Half-open, matching CanConvert: the hold protects [created, expires), so at the expiry
        // instant itself it is already done. Asserted because an off-by-one here either reclaims
        // units a second early or leaves them an interval late.
        var pool = await SeedPoolAsync(capacity: 10);
        var hold = await PlaceAsync(pool, quantity: 1, expiresInMinutes: 10);

        var expiry = await ExpiryOf(hold);

        await Repository().ExpireHoldsAsync(expiry.AddTicks(-1), 500, Token);
        (await StatusOf(hold)).ShouldBe(
            HoldStatus.Active,
            "a hold one tick before its expiry still protects its units");

        await Repository().ExpireHoldsAsync(expiry, 500, Token);
        (await StatusOf(hold)).ShouldBe(
            HoldStatus.Expired,
            "the window is half-open, so the hold is done at the expiry instant itself");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    /// <summary>
    /// Sweeps until a pass finds nothing, so leftovers from other tests cannot leave this test's
    /// own holds unswept behind a full batch.
    /// </summary>
    private async Task SweepUntilDrainedAsync(int batchSize)
    {
        for (var i = 0; i < 50; i++)
        {
            if (await Repository().ExpireHoldsAsync(Now, batchSize, Token) == 0)
            {
                return;
            }
        }
    }

    private IInventoryRepository Repository() =>
        _factory.Services.CreateScope().ServiceProvider.GetRequiredService<IInventoryRepository>();

    private async Task<PoolSnapshot> ReadPoolAsync(Guid poolId)
    {
        await using var context = _fixture.CreateContext(_tenant);
        var pool = await context.InventoryPools.AsNoTracking().SingleAsync(p => p.Id == poolId, Token);

        return new PoolSnapshot(pool.Id, pool.SlotId, pool.ChannelId, pool.Capacity, pool.Held, pool.Sold);
    }

    private async Task<HoldStatus> StatusOf(Guid holdId)
    {
        await using var context = _fixture.CreateContext(_tenant);

        return (await context.Holds.AsNoTracking().SingleAsync(h => h.Id == holdId, Token)).Status;
    }

    private async Task<DateTimeOffset> ExpiryOf(Guid holdId)
    {
        await using var context = _fixture.CreateContext(_tenant);

        return (await context.Holds.AsNoTracking().SingleAsync(h => h.Id == holdId, Token)).ExpiresAt;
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

        return pool.Id;
    }

    private async Task<Guid> PlaceAsync(Guid poolId, int quantity, int expiresInMinutes)
    {
        await using var context = _fixture.CreateContext(_tenant);
        var slotId = (await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.Id == poolId, Token)).SlotId;

        var now = DateTimeOffset.UtcNow;
        var hold = Hold.Place(
            _tenant.OrganizationId,
            poolId,
            slotId,
            Guid.CreateVersion7(),
            quantity,
            now,
            now.AddMinutes(Math.Max(expiresInMinutes, 1))).Value;

        (await Repository().PlaceHoldAsync(hold, Token)).ShouldNotBeNull();

        // Placed live, then rewound: Hold.Place refuses an expiry in the past, which is the
        // behaviour HoldTests pins, so an already-lapsed hold cannot be constructed directly.
        if (expiresInMinutes <= 0)
        {
            await context.Holds
                .Where(h => h.Id == hold.Id)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(h => h.ExpiresAt, now.AddMinutes(expiresInMinutes)),
                    Token);
        }

        return hold.Id;
    }
}
