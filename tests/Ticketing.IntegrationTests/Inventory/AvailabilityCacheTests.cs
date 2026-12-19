using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Inventory;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Inventory;

/// <summary>
/// The 2-second availability cache (spec section 6), against real Redis.
/// </summary>
/// <remarks>
/// What matters here is not that the cache stores things, but that it never outlives a real
/// change. A slot selling out is the one update buyers must see immediately, so every inventory
/// change evicts the key rather than waiting out the TTL.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AvailabilityCacheTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly TestTenantContext _tenant = new() { OrganizationId = Guid.CreateVersion7() };

    public AvailabilityCacheTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory { TenantOverride = _tenant };
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
        _factory.ConfigurationOverrides["ConnectionStrings:Redis"] = fixture.RedisConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Availability_IsServedFromTheCacheOnTheSecondRead()
    {
        var (slotId, _) = await SeedPoolAsync(capacity: 10);

        var first = await Service().GetAvailabilityAsync(slotId, Token);
        first.IsSuccess.ShouldBeTrue();

        // Change the row behind the cache's back. A cached second read still reports the old
        // number, which is how we know it came from Redis and not from SQL.
        await SetCapacityBehindTheCacheAsync(slotId, 999);

        var second = await Service().GetAvailabilityAsync(slotId, Token);

        second.Value.Capacity.ShouldBe(10, "the second read must come from the cache");
    }

    [Fact]
    public async Task Availability_IsEvictedWhenAHoldIsPlaced()
    {
        // The case that matters. If a sale left the cache in place, the slot would keep offering
        // units that are gone for up to the TTL.
        var (slotId, poolId) = await SeedPoolAsync(capacity: 10);

        (await Service().GetAvailabilityAsync(slotId, Token)).Value.Available.ShouldBe(10);

        await PlaceHoldAsync(poolId, slotId, quantity: 4);
        await Cache().EvictAsync(slotId, Token);

        var after = await Service().GetAvailabilityAsync(slotId, Token);

        after.Value.Held.ShouldBe(4);
        after.Value.Available.ShouldBe(6);
    }

    [Fact]
    public async Task Cache_RoundTripsEveryCount()
    {
        var response = new AvailabilityResponse(Guid.CreateVersion7(), 100, 7, 3, 90);

        await Cache().SetAsync(response, Token);
        var cached = await Cache().GetAsync(response.SlotId, Token);

        cached.ShouldNotBeNull();
        cached.ShouldBe(response);
    }

    [Fact]
    public async Task Cache_IsScopedPerOrganization()
    {
        // The key carries the organization, so one tenant can never read another's counts.
        var slotId = Guid.CreateVersion7();
        await Cache().SetAsync(new AvailabilityResponse(slotId, 50, 0, 0, 50), Token);

        _tenant.OrganizationId = Guid.CreateVersion7();

        (await Cache().GetAsync(slotId, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task Cache_WithRedisUnreachable_DegradesToADatabaseRead()
    {
        // A cache outage must slow the site down, not take it offline. Availability is on the
        // browse path, so propagating the failure would convert a performance problem into an
        // availability one.
        using var offline = new TicketingApiFactory { TenantOverride = _tenant };
        offline.ConfigurationOverrides["ConnectionStrings:Ticketing"] = _fixture.ConnectionString;

        // A port nothing is listening on, with a short timeout so the test does not wait out the
        // default reconnect budget.
        offline.ConfigurationOverrides["ConnectionStrings:Redis"] =
            "127.0.0.1:6300,connectTimeout=200,syncTimeout=200,abortConnect=false";

        var (slotId, _) = await SeedPoolAsync(capacity: 25);

        using var scope = offline.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<InventoryService>();

        var result = await service.GetAvailabilityAsync(slotId, Token);

        result.IsSuccess.ShouldBeTrue("a Redis outage must not fail an availability read");
        result.Value.Available.ShouldBe(25);
    }

    [Fact]
    public async Task Availability_ForASlotWithNoPool_IsNotCached()
    {
        // A missing pool is a provisioning fault someone is probably about to fix. Caching the
        // absence would keep reporting 404 for the TTL after they had.
        var slotId = Guid.CreateVersion7();

        (await Service().GetAvailabilityAsync(slotId, Token)).IsFailure.ShouldBeTrue();
        (await Cache().GetAsync(slotId, Token)).ShouldBeNull();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private InventoryService Service() =>
        _factory.Services.CreateScope().ServiceProvider.GetRequiredService<InventoryService>();

    private IAvailabilityCache Cache() =>
        _factory.Services.CreateScope().ServiceProvider.GetRequiredService<IAvailabilityCache>();

    private async Task SetCapacityBehindTheCacheAsync(Guid slotId, int capacity)
    {
        await using var context = _fixture.CreateContext(_tenant);

        await context.InventoryPools
            .Where(p => p.SlotId == slotId)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.Capacity, capacity), Token);
    }

    private async Task<(Guid SlotId, Guid PoolId)> SeedPoolAsync(int capacity)
    {
        await using var context = _fixture.CreateContext(_tenant);

        var start = DateTimeOffset.UtcNow.AddDays(30);
        var slot = Slot.Create(
            _tenant.OrganizationId, Guid.CreateVersion7(), start, start.AddHours(2), null, start).Value;
        var pool = InventoryPool.Open(_tenant.OrganizationId, slot.Id, capacity).Value;

        context.Slots.Add(slot);
        context.InventoryPools.Add(pool);
        await context.SaveChangesAsync(Token);

        return (slot.Id, pool.Id);
    }

    private async Task PlaceHoldAsync(Guid poolId, Guid slotId, int quantity)
    {
        using var scope = _factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IInventoryRepository>();

        var now = DateTimeOffset.UtcNow;
        var hold = Hold.Place(
            _tenant.OrganizationId, poolId, slotId, Guid.CreateVersion7(),
            quantity, now, now.AddMinutes(10)).Value;

        (await repository.PlaceHoldAsync(hold, Token)).ShouldNotBeNull();
    }
}
