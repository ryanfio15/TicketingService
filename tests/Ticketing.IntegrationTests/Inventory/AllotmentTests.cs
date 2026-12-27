using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Inventory;

/// <summary>
/// Channel allotments (spec section 6): units reserved for a partner, drawn before the shared
/// pool, optionally falling back to it, and released when unsold.
/// </summary>
/// <remarks>
/// The property that matters throughout is conservation. Allotted units are carved out of the
/// shared pool rather than added alongside it, so no sequence of allotment changes may alter the
/// slot's total capacity. Treating an allotment as extra capacity would be the easiest way to
/// oversell a venue: every partner block would quietly raise the building's occupancy.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AllotmentTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly TestTenantContext _tenant = new() { OrganizationId = Guid.CreateVersion7() };

    public AllotmentTests(DatabaseFixture fixture)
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
    public async Task SetAllotment_CarvesUnitsOutOfTheSharedPool()
    {
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = Guid.CreateVersion7();

        var change = await Repository()
            .SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 30, false, null, Token);

        change.Applied.ShouldBeTrue();

        (await SharedOf(slotId)).Capacity.ShouldBe(70);
        (await AllotmentOf(slotId, channelId))!.Capacity.ShouldBe(30);
        await TotalCapacityShouldStillBe(slotId, 100);
    }

    [Fact]
    public async Task SetAllotment_Resizing_MovesOnlyTheDifference()
    {
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = Guid.CreateVersion7();

        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 30, false, null, Token);
        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 50, false, null, Token);

        (await SharedOf(slotId)).Capacity.ShouldBe(50);
        (await AllotmentOf(slotId, channelId))!.Capacity.ShouldBe(50);
        await TotalCapacityShouldStillBe(slotId, 100);
    }

    [Fact]
    public async Task SetAllotment_ToZero_GivesEveryUnitBack()
    {
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = Guid.CreateVersion7();

        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 40, false, null, Token);
        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 0, false, null, Token);

        (await SharedOf(slotId)).Capacity.ShouldBe(100);
        await TotalCapacityShouldStillBe(slotId, 100);
    }

    [Fact]
    public async Task SetAllotment_LargerThanTheSharedPoolHasSpare_IsRefusedEntirely()
    {
        // Both sides must refuse together. An allotment that grew without the shared pool
        // shrinking would invent capacity out of nothing.
        var slotId = await SeedSlotAsync(capacity: 50);
        var channelId = Guid.CreateVersion7();

        var change = await Repository()
            .SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 80, false, null, Token);

        change.Applied.ShouldBeFalse();
        change.SharedApplied.ShouldBeFalse("the shared pool is the side that could not pay");

        (await SharedOf(slotId)).Capacity.ShouldBe(50, "nothing may be written when either side fails");
        (await AllotmentOf(slotId, channelId)).ShouldBeNull();
        await TotalCapacityShouldStillBe(slotId, 50);
    }

    [Fact]
    public async Task SetAllotment_WouldStrandUnitsTheSharedPoolHasSold_IsRefused()
    {
        var slotId = await SeedSlotAsync(capacity: 100);
        await PlaceOnSharedAsync(slotId, quantity: 60);

        var change = await Repository()
            .SetAllotmentAsync(Guid.CreateVersion7(), slotId, Guid.CreateVersion7(), 50, false, null, Token);

        change.Applied.ShouldBeFalse();
        (await SharedOf(slotId)).Capacity.ShouldBe(100);
    }

    [Fact]
    public async Task SetAllotment_ShrinkingBelowWhatTheChannelCommitted_IsRefused()
    {
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = Guid.CreateVersion7();

        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 40, false, null, Token);
        var allotment = await AllotmentOf(slotId, channelId);
        await PlaceAsync(allotment!.PoolId, slotId, quantity: 25);

        var change = await Repository()
            .SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 10, false, null, Token);

        change.Applied.ShouldBeFalse();
        change.AllotmentApplied.ShouldBeFalse("the allotment is the side that refused");

        (await AllotmentOf(slotId, channelId))!.Capacity.ShouldBe(40);
        await TotalCapacityShouldStillBe(slotId, 100);
    }

    [Fact]
    public async Task PlaceHold_WithAChannelToken_DrawsFromTheAllotmentFirst()
    {
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = await SeedActiveChannelAsync();
        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 20, false, null, Token);

        _tenant.ChannelId = channelId;
        var placed = await PlaceThroughServiceAsync(slotId, quantity: 5);

        placed.IsSuccess.ShouldBeTrue();

        (await AllotmentOf(slotId, channelId))!.Held.ShouldBe(5);
        (await SharedOf(slotId)).Held.ShouldBe(0, "the shared pool must be untouched");
    }

    [Fact]
    public async Task PlaceHold_WhenTheAllotmentIsSpentAndFallbackIsOff_IsRefused()
    {
        // A hard cap. The shared pool has 95 units free, but this channel may not have them.
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = await SeedActiveChannelAsync();
        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 5, false, null, Token);

        _tenant.ChannelId = channelId;
        (await PlaceThroughServiceAsync(slotId, quantity: 5)).IsSuccess.ShouldBeTrue();

        var refused = await PlaceThroughServiceAsync(slotId, quantity: 1);

        refused.IsFailure.ShouldBeTrue();
        refused.Error.ShouldBe(InventoryErrors.Insufficient);
        (await SharedOf(slotId)).Held.ShouldBe(0);
    }

    [Fact]
    public async Task PlaceHold_WhenTheAllotmentIsSpentAndFallbackIsOn_DrawsFromShared()
    {
        // A guaranteed minimum rather than a cap.
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = await SeedActiveChannelAsync();
        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 5, true, null, Token);

        _tenant.ChannelId = channelId;
        (await PlaceThroughServiceAsync(slotId, quantity: 5)).IsSuccess.ShouldBeTrue();

        var fellBack = await PlaceThroughServiceAsync(slotId, quantity: 3);

        fellBack.IsSuccess.ShouldBeTrue();
        (await AllotmentOf(slotId, channelId))!.Held.ShouldBe(5);
        (await SharedOf(slotId)).Held.ShouldBe(3);
    }

    [Fact]
    public async Task PlaceHold_WithNoChannel_NeverReachesAnAllotment()
    {
        // Direct sales and the box office must not be able to spend a partner's reserved units.
        var slotId = await SeedSlotAsync(capacity: 10);
        var channelId = Guid.CreateVersion7();
        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 8, false, null, Token);

        _tenant.ChannelId = null;

        // Shared has 2 units left, so a request for 3 must fail rather than dip into the allotment.
        (await PlaceThroughServiceAsync(slotId, quantity: 3)).IsFailure.ShouldBeTrue();
        (await PlaceThroughServiceAsync(slotId, quantity: 2)).IsSuccess.ShouldBeTrue();

        (await AllotmentOf(slotId, channelId))!.Held.ShouldBe(0);
    }

    [Fact]
    public async Task ReleaseDueAllotments_ReturnsOnlyTheUnsoldRemainder()
    {
        // What the channel has already taken stays theirs: a release must never pull units out
        // from under a basket somebody is part-way through.
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = Guid.CreateVersion7();
        var releaseAt = DateTimeOffset.UtcNow.AddMinutes(-1);

        await Repository().SetAllotmentAsync(
            Guid.CreateVersion7(), slotId, channelId, 40, false, releaseAt, Token);

        var allotment = await AllotmentOf(slotId, channelId);
        await PlaceAsync(allotment!.PoolId, slotId, quantity: 15);

        await ReleaseUntilDrainedAsync();

        var after = await AllotmentOf(slotId, channelId);
        after!.Capacity.ShouldBe(15, "capacity drops to what the channel has committed");
        after.Held.ShouldBe(15);
        after.Available.ShouldBe(0);
        after.ReleaseAt.ShouldBeNull("a released allotment must not be released again");

        (await SharedOf(slotId)).Capacity.ShouldBe(85, "the 25 unsold units came back");
        await TotalCapacityShouldStillBe(slotId, 100);
    }

    [Fact]
    public async Task ReleaseDueAllotments_LeavesAllotmentsWhoseTimeHasNotCome()
    {
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = Guid.CreateVersion7();

        await Repository().SetAllotmentAsync(
            Guid.CreateVersion7(), slotId, channelId, 40, false, DateTimeOffset.UtcNow.AddHours(5), Token);

        await ReleaseUntilDrainedAsync();

        (await AllotmentOf(slotId, channelId))!.Capacity.ShouldBe(40);
        (await SharedOf(slotId)).Capacity.ShouldBe(60);
    }

    [Fact]
    public async Task ReleaseDueAllotments_WithNoReleaseTime_KeepsTheUnits()
    {
        var slotId = await SeedSlotAsync(capacity: 100);
        var channelId = Guid.CreateVersion7();

        await Repository().SetAllotmentAsync(Guid.CreateVersion7(), slotId, channelId, 40, false, null, Token);

        await ReleaseUntilDrainedAsync();

        (await AllotmentOf(slotId, channelId))!.Capacity.ShouldBe(40);
    }

    [Fact]
    public async Task SetAllotment_UnderConcurrentResizing_ConservesTotalCapacity()
    {
        // Several admins editing allotments on one slot at once. Whatever interleaving occurs, the
        // units must neither multiply nor vanish.
        var slotId = await SeedSlotAsync(capacity: 200);
        var channels = Enumerable.Range(0, 4).Select(_ => Guid.CreateVersion7()).ToList();

        var edits = channels
            .SelectMany(channel => Enumerable.Range(1, 10).Select(size => (channel, size * 5)))
            .Select(edit => Task.Run(
                async () => await Repository().SetAllotmentAsync(
                    Guid.CreateVersion7(), slotId, edit.channel, edit.Item2, false, null, Token),
                Token))
            .ToList();

        await Task.WhenAll(edits);

        await TotalCapacityShouldStillBe(slotId, 200);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IInventoryRepository Repository() =>
        _factory.Services.CreateScope().ServiceProvider.GetRequiredService<IInventoryRepository>();

    private async Task TotalCapacityShouldStillBe(Guid slotId, int expected)
    {
        await using var context = _fixture.CreateContext(_tenant);
        var total = await context.InventoryPools
            .AsNoTracking()
            .Where(p => p.SlotId == slotId)
            .SumAsync(p => p.Capacity, Token);

        total.ShouldBe(
            expected,
            "allotments carve units out of the shared pool, so the slot's total must never change");
    }

    private async Task<PoolSnapshot> SharedOf(Guid slotId) =>
        (await Repository().FindPoolAsync(slotId, null, Token))!;

    private async Task<PoolSnapshot?> AllotmentOf(Guid slotId, Guid channelId) =>
        await Repository().FindPoolAsync(slotId, channelId, Token);

    private async Task ReleaseUntilDrainedAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            if (await Repository().ReleaseDueAllotmentsAsync(DateTimeOffset.UtcNow, 500, Token) == 0)
            {
                return;
            }
        }
    }

    /// <summary>Creates a real, active channel and returns its id.</summary>
    /// <remarks>
    /// The three tests that place a hold through a channel token need the channel to exist: since
    /// M6 the selling path resolves the <c>channel_id</c> claim against the Channels table and
    /// refuses a claim that names nothing. An invented id used to pass straight through, so those
    /// tests were asserting against a token shape no deployment can produce — ADR 0007's own
    /// trap, one level down. The allotment-arithmetic tests above keep their bare GUIDs on
    /// purpose: they drive the repository directly and never resolve a channel.
    /// </remarks>
    private async Task<Guid> SeedActiveChannelAsync()
    {
        await using var context = _fixture.CreateContext(_tenant);

        var channel = Channel.Create(
            _tenant.OrganizationId,
            "Allotment partner",
            $"P{Guid.NewGuid():N}"[..16],
            ChannelType.Partner,
            ChannelPaymentMode.Collected,
            ChannelCatalogMode.AllProducts).Value;

        channel.Activate();

        context.Channels.Add(channel);
        await context.SaveChangesAsync(Token);

        return channel.Id;
    }

    private async Task<Guid> SeedSlotAsync(int capacity)
    {
        await using var context = _fixture.CreateContext(_tenant);

        var product = Product.Create(
            _tenant.OrganizationId, Guid.CreateVersion7(), "Allotment Product",
            ProductKind.Event, null, capacity).Value;

        var start = DateTimeOffset.UtcNow.AddDays(30);
        var slot = Slot.Create(
            _tenant.OrganizationId, product.Id, start, start.AddHours(2), null, start).Value;
        var pool = InventoryPool.Open(_tenant.OrganizationId, slot.Id, capacity).Value;

        var ticketType = TicketType.Create(
            _tenant.OrganizationId, product.Id, "ADULT", "Adult", null, 1, 50).Value;

        context.Products.Add(product);
        context.Slots.Add(slot);
        context.InventoryPools.Add(pool);
        context.TicketTypes.Add(ticketType);
        await context.SaveChangesAsync(Token);

        _ticketTypeId = ticketType.Id;

        return slot.Id;
    }

    private Guid _ticketTypeId;

    private async Task<Result> PlaceThroughServiceAsync(Guid slotId, int quantity)
    {
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<InventoryService>();

        var result = await service
            .PlaceHoldAsync(slotId, new PlaceHoldRequest(_ticketTypeId, quantity), Token)
            .ConfigureAwait(false);

        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    private async Task PlaceOnSharedAsync(Guid slotId, int quantity)
    {
        var shared = await SharedOf(slotId);
        await PlaceAsync(shared.PoolId, slotId, quantity);
    }

    private async Task PlaceAsync(Guid poolId, Guid slotId, int quantity)
    {
        var now = DateTimeOffset.UtcNow;
        var hold = Hold.Place(
            _tenant.OrganizationId, poolId, slotId, Guid.CreateVersion7(),
            quantity, now, now.AddMinutes(10)).Value;

        (await Repository().PlaceHoldAsync(hold, Token)).ShouldNotBeNull();
    }
}
