using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Inventory;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Inventory;

/// <summary>
/// Hold transitions, and the races between them. Spec section 6: "A hold can never be released
/// twice or released after it converted."
/// </summary>
/// <remarks>
/// The failure these guard against is stranded inventory — units the pool counts as held that no
/// live hold justifies, or units returned twice so the pool claims more available than exist.
/// Neither shows up as an error at the time; both surface later as a slot that oversells or one
/// that can never sell out.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class HoldLifecycleTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly TestTenantContext _tenant = new() { OrganizationId = Guid.CreateVersion7() };

    public HoldLifecycleTests(DatabaseFixture fixture)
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
    public async Task Release_ReturnsTheUnitsOnce()
    {
        var (pool, hold) = await SeedHoldAsync(capacity: 10, quantity: 3);

        (await Repository().ReleaseHoldAsync(hold, _tenant.OrganizationId, Token)).ShouldBeTrue();

        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(0);
        after.Available.ShouldBe(10);
        (await ReadHoldStatusAsync(hold)).ShouldBe(HoldStatus.Released);
    }

    [Fact]
    public async Task Release_CalledTwice_ReturnsTheUnitsOnlyOnce()
    {
        // The second call must be a no-op, not a second decrement. Without the Status guard the
        // pool would end up claiming 13 of 10 units available.
        var (pool, hold) = await SeedHoldAsync(capacity: 10, quantity: 3);

        (await Repository().ReleaseHoldAsync(hold, _tenant.OrganizationId, Token)).ShouldBeTrue();
        (await Repository().ReleaseHoldAsync(hold, _tenant.OrganizationId, Token)).ShouldBeFalse();

        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(0);
        after.Available.ShouldBe(10);
    }

    [Fact]
    public async Task Release_With20ConcurrentCallers_ReturnsTheUnitsExactlyOnce()
    {
        var (pool, hold) = await SeedHoldAsync(capacity: 10, quantity: 4);

        var attempts = Enumerable
            .Range(0, 20)
            .Select(_ => Task.Run(async () => await Repository().ReleaseHoldAsync(hold, _tenant.OrganizationId, Token), Token))
            .ToList();

        var results = await Task.WhenAll(attempts);

        results.Count(released => released).ShouldBe(1, "exactly one caller may release a hold");

        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(0);
    }

    [Fact]
    public async Task ConvertAndRelease_Racing_LetExactlyOneWinAndCountersStayConsistent()
    {
        // The dangerous pair. If both applied, the pool would show the units released *and* sold:
        // Held would go negative or Sold would count units nobody paid for.
        var (pool, hold) = await SeedHoldAsync(capacity: 10, quantity: 2);

        var convert = Task.Run(
            async () => await Repository().ConvertHoldAsync(hold, _tenant.OrganizationId, DateTimeOffset.UtcNow, Token),
            Token);
        var release = Task.Run(async () => await Repository().ReleaseHoldAsync(hold, _tenant.OrganizationId, Token), Token);

        var converted = await convert;
        var released = await release;

        (converted ^ released).ShouldBeTrue("exactly one of convert and release may apply");

        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(0);
        after.Sold.ShouldBe(converted ? 2 : 0);
        after.Available.ShouldBe(converted ? 8 : 10);
    }

    [Fact]
    public async Task Convert_MovesUnitsFromHeldToSold()
    {
        var (pool, hold) = await SeedHoldAsync(capacity: 10, quantity: 3);

        (await Repository().ConvertHoldAsync(hold, _tenant.OrganizationId, DateTimeOffset.UtcNow, Token)).ShouldBeTrue();

        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(0);
        after.Sold.ShouldBe(3);
        after.Available.ShouldBe(7);
        (await ReadHoldStatusAsync(hold)).ShouldBe(HoldStatus.Converted);
    }

    [Fact]
    public async Task Convert_AfterTheHoldHasLapsed_IsRefusedEvenThoughTheRowIsStillActive()
    {
        // Spec section 6: "Checkout also checks expiry itself, so a slow sweep never lets an
        // expired hold convert." The sweep has not run here, so the row is still Active -- the
        // statement's own ExpiresAt test is the only thing standing in the way.
        var (pool, hold) = await SeedHoldAsync(capacity: 10, quantity: 3, expiresInMinutes: -1);

        (await ReadHoldStatusAsync(hold)).ShouldBe(HoldStatus.Active);

        var converted = await Repository()
            .ConvertHoldAsync(hold, _tenant.OrganizationId, DateTimeOffset.UtcNow, Token);

        converted.ShouldBeFalse();

        var after = await ReadPoolAsync(pool);
        after.Sold.ShouldBe(0);
        after.Held.ShouldBe(3, "a refused conversion must not move the units either way");
    }

    [Fact]
    public async Task Extend_Once_Succeeds_AndASecondAttemptIsRefused()
    {
        // "Once" is the point. A client retrying checkout must not be able to hold inventory
        // indefinitely by extending on every attempt.
        var (_, hold) = await SeedHoldAsync(capacity: 10, quantity: 1);
        var now = DateTimeOffset.UtcNow;

        (await Repository().ExtendHoldAsync(hold, now.AddMinutes(15), now, Token)).ShouldBeTrue();
        (await Repository().ExtendHoldAsync(hold, now.AddMinutes(30), now, Token)).ShouldBeFalse();

        await using var context = _fixture.CreateContext(_tenant);
        var stored = await context.Holds.AsNoTracking().SingleAsync(h => h.Id == hold, Token);

        stored.ExtendedAt.ShouldNotBeNull();
        stored.ExpiresAt.ShouldBeLessThan(now.AddMinutes(16));
    }

    [Fact]
    public async Task Extend_DoesNotChangeTheCounters()
    {
        // The units were already held; extending only changes for how long.
        var (pool, hold) = await SeedHoldAsync(capacity: 10, quantity: 4);
        var now = DateTimeOffset.UtcNow;

        await Repository().ExtendHoldAsync(hold, now.AddMinutes(15), now, Token);

        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(4);
        after.Sold.ShouldBe(0);
    }

    [Fact]
    public async Task Extend_AnAlreadyLapsedHold_IsRefused()
    {
        var (_, hold) = await SeedHoldAsync(capacity: 10, quantity: 1, expiresInMinutes: -1);

        var extended = await Repository()
            .ExtendHoldAsync(hold, DateTimeOffset.UtcNow.AddMinutes(15), DateTimeOffset.UtcNow, Token);

        extended.ShouldBeFalse("reviving a lapsed hold would take units that are back on sale");
    }

    [Fact]
    public async Task Release_ForAnotherTenantsHold_DoesNothing()
    {
        var (pool, hold) = await SeedHoldAsync(capacity: 10, quantity: 3);
        var owner = _tenant.OrganizationId;

        // The organization is now an argument rather than ambient state, so this asks the
        // statement's own guard directly: another tenant's id must not release this hold.
        var stranger = Guid.CreateVersion7();
        (await Repository().ReleaseHoldAsync(hold, stranger, Token)).ShouldBeFalse();
        var after = await ReadPoolAsync(pool);
        after.Held.ShouldBe(3);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IInventoryRepository Repository() =>
        _factory.Services.CreateScope().ServiceProvider.GetRequiredService<IInventoryRepository>();

    private async Task<PoolSnapshot> ReadPoolAsync(Guid poolId)
    {
        await using var context = _fixture.CreateContext(_tenant);
        var pool = await context.InventoryPools.AsNoTracking().SingleAsync(p => p.Id == poolId, Token);

        return new PoolSnapshot(pool.Id, pool.SlotId, pool.ChannelId, pool.Capacity, pool.Held, pool.Sold);
    }

    private async Task<HoldStatus> ReadHoldStatusAsync(Guid holdId)
    {
        await using var context = _fixture.CreateContext(_tenant);

        return (await context.Holds.AsNoTracking().SingleAsync(h => h.Id == holdId, Token)).Status;
    }

    private async Task<(Guid PoolId, Guid HoldId)> SeedHoldAsync(
        int capacity,
        int quantity,
        int expiresInMinutes = 10)
    {
        await using var context = _fixture.CreateContext(_tenant);

        var start = DateTimeOffset.UtcNow.AddDays(30);
        var slot = Slot.Create(
            _tenant.OrganizationId, Guid.CreateVersion7(), start, start.AddHours(2), null, start).Value;
        var pool = InventoryPool.Open(_tenant.OrganizationId, slot.Id, capacity).Value;

        context.Slots.Add(slot);
        context.InventoryPools.Add(pool);
        await context.SaveChangesAsync(Token);

        // Placed through the real statement, so the counters start consistent. A hold inserted by
        // hand would let a transition test pass against a pool that was never actually debited.
        var now = DateTimeOffset.UtcNow;
        var hold = Hold.Place(
            _tenant.OrganizationId,
            pool.Id,
            slot.Id,
            Guid.CreateVersion7(),
            quantity,
            now,
            // Already-lapsed holds are created by placing them live and then rewinding the
            // expiry, because Hold.Place refuses an expiry in the past -- which is itself the
            // behaviour HoldTests pins.
            now.AddMinutes(Math.Max(expiresInMinutes, 1))).Value;

        var placed = await Repository().PlaceHoldAsync(hold, Token);
        placed.ShouldNotBeNull();

        if (expiresInMinutes <= 0)
        {
            await context.Holds
                .Where(h => h.Id == hold.Id)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(h => h.ExpiresAt, now.AddMinutes(expiresInMinutes)),
                    Token);
        }

        return (pool.Id, hold.Id);
    }
}
