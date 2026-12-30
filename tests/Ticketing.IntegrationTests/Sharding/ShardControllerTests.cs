using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Orders;
using Ticketing.Application.Sharding;
using Ticketing.Application.Sharding.Planning;
using Ticketing.Domain.Common;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>The controller adds, fills and empties databases without help (ADR 0026).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ShardControllerTests(DatabaseFixture fixture) : SplitOrderTestBase(fixture)
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private readonly IOptions<PlannerOptions> _options =
        Options.Create(new PlannerOptions { SpareShards = 0, MaxShards = 6 });

    private ShardLoadReader? _reader;

    private ShardCatalog Catalog => Factory.Services.GetRequiredService<ShardCatalog>();

    /// <inheritdoc />
    protected override async Task PrepareAsync()
    {
        await using var control = new SqlConnection(Shards[0]);
        await control.ExecuteAsync(
            """
            UPDATE Shards SET State = N'Removed' WHERE IsConfigured = 0;
            UPDATE Shards SET RatedOrdersPerSecond = 100,
                              State = CASE WHEN IsConfigured = 1 THEN N'Active' ELSE State END;
            """);

        // Sales that another test planned would count as well.
        foreach (var address in Shards)
        {
            await using var shard = new SqlConnection(address);
            await shard.ExecuteAsync("UPDATE Slots SET SalesOpenAt = NULL WHERE SalesOpenAt IS NOT NULL;");
        }

        Factory.ConfigurationOverrides["ShardPool:ConnectionPattern"] =
            new SqlConnectionStringBuilder(Shards[0]) { InitialCatalog = "Ticketing_{name}" }.ConnectionString;
    }

    [Fact]
    public async Task Controller_FromTheSalesCalendar_AddsFillsAndEmptiesShardsWithoutHelp()
    {
        // Five events of 60 orders/s open together tomorrow. A shard is full at 70, and there are three.
        var opensAt = _clock.GetUtcNow().AddHours(20);
        var events = Events.Append(await CreateEventAsync("Fourth")).Append(await CreateEventAsync("Fifth")).ToList();
        var orders = new List<OrderResponse>();

        foreach (var sold in events)
        {
            orders.Add(await BuyAsync(sold, quantity: 2));
            (await PublishAsync(sold.ProductId, 60)).ExpectedOrdersPerSecond.ShouldBe(60);
            await using var shard = new SqlConnection(Shards[sold.Shard]);
            await shard.ExecuteAsync(
                "UPDATE Slots SET SalesOpenAt = @At WHERE Id = @Id;", new { At = opensAt, Id = sold.SlotId });
        }

        await RunPassesAsync(12);

        // Two were added, and every event has one for itself.
        var places = await PlacesAsync(events);
        places.Values.Distinct().Count().ShouldBe(5);
        var added = places.Values.Where(name => name.StartsWith("pool", StringComparison.Ordinal)).ToList();
        added.Count.ShouldBe(2);
        (await StatesAsync()).Values.Count(state => state == ShardState.Active).ShouldBe(5);

        // Before the opening nothing changes any more, and right around it nothing moves.
        (await RunPassAsync()).ShouldBeEmpty();
        _clock.Advance(TimeSpan.FromHours(20));
        (await RunPassAsync()).ShouldBeEmpty();

        // Three quiet days later both are emptied again, one after the other.
        _clock.Advance(TimeSpan.FromDays(2));
        await RunPassAsync();
        _clock.Advance(TimeSpan.FromHours(25));
        await RunPassesAsync(12);
        (await PlacesAsync(events)).Values.ShouldAllBe(name => !added.Contains(name));
        (await StatesAsync()).Where(shard => added.Contains(shard.Key))
            .ShouldAllBe(shard => shard.Value == ShardState.Empty);

        // A week later the old copies go, and with them the last reason to keep the databases.
        _clock.Advance(TimeSpan.FromDays(8));
        await CreateMover().DeleteOldCopiesAsync(Token);
        await FinishSendingAsync(added);
        await RunPassesAsync(3);
        (await StatesAsync()).Where(shard => added.Contains(shard.Key))
            .ShouldAllBe(shard => shard.Value == ShardState.Archived);

        // Only what a person approved is deleted.
        await using (var context = On(0))
        {
            (await CreateLifecycle(context).ApproveRemovalAsync(added[0], "the tester", Token)).ShouldBeTrue();
        }

        await RunPassesAsync(2);
        var states = await StatesAsync();
        states[added[0]].ShouldBe(ShardState.Removed);
        states[added[1]].ShouldBe(ShardState.Archived);

        foreach (var order in orders)
        {
            (await OrderAsync(order.Id)).Total.ShouldBe(order.Total);
            (await TicketsAsync(order.Id)).Count.ShouldBe(2);
        }
    }

    [Fact]
    public async Task ListMoves_NearASalesOpening_HoldsBackAllButTheOnesThatBegan()
    {
        await using var context = On(0);
        await RunPassAsync();
        var move = (await CreateMover().RequestAsync(RoutedId.SliceOf(Away.ProductId), "two", "test", Token))
            .ShouldNotBeNull();
        (await CreateController(context).ListMovesAsync(Token)).ShouldContain(move);

        await using (var shard = new SqlConnection(Shards[Home.Shard]))
        {
            await shard.ExecuteAsync(
                "UPDATE Slots SET SalesOpenAt = @At WHERE Id = @Id;",
                new { At = _clock.GetUtcNow().AddMinutes(30), Id = Home.SlotId });
        }

        (await CreateController(context).ListMovesAsync(Token)).ShouldNotContain(move);

        await using var control = new SqlConnection(Shards[0]);
        await control.ExecuteAsync("UPDATE SliceMoves SET State = N'Running' WHERE Id = @Id;", new { Id = move });
        (await CreateController(context).ListMovesAsync(Token)).ShouldContain(move);
        (await CreateMover().RunAsync(move, Token)).ShouldBe(SliceMoveState.Done);
    }

    [Fact]
    public async Task Read_AfterSalesAndAMove_CountsOnlyNewOrders()
    {
        var reader = new ShardLoadReader(_options, _clock);
        var (source, target) = (Catalog.Get("three"), Catalog.Get("two"));
        var slice = RoutedId.SliceOf(Away.ProductId);
        await reader.ReadAsync(source, Token);
        await BuyAsync(Away, quantity: 1);
        await BuyAsync(Away, quantity: 1);
        await BuyAsync(Away, quantity: 1);
        _clock.Advance(TimeSpan.FromMinutes(5));

        // One that was begun long ago, as all are when the shard has too much to do.
        await using (var shard = new SqlConnection(source.ConnectionString))
        {
            await shard.ExecuteAsync(
                "UPDATE TOP (1) Orders SET CreatedAt = DATEADD(hour, -1, CreatedAt) WHERE dbo.SliceOf(Id) = @slice;",
                new { slice });
        }

        (await reader.ReadAsync(source, Token))[slice].OrdersPerSecond.ShouldBe(3 / 300.0, 0.0001);
        await reader.ReadAsync(target, Token);

        // The orders arrive as new rows, but nobody has just bought them.
        var move = (await CreateMover().RequestAsync(slice, "two", "test", Token)).ShouldNotBeNull();
        (await CreateMover().RunAsync(move, Token)).ShouldBe(SliceMoveState.Done);
        _clock.Advance(TimeSpan.FromMinutes(5));

        (await reader.ReadAsync(target, Token)).ShouldNotContainKey(slice);
    }

    [Fact]
    public async Task Read_WithoutAnExpectedNumber_EstimatesItFromTheStock()
    {
        await using (var shard = new SqlConnection(Shards[Away.Shard]))
        {
            await shard.ExecuteAsync(
                "UPDATE Slots SET SalesOpenAt = @At WHERE Id = @Id;",
                new { At = _clock.GetUtcNow().AddHours(3), Id = Away.SlotId });
        }

        var load = await new ShardLoadReader(_options, _clock).ReadAsync(Catalog.Get("three"), Token);

        // 100 units, 2 to an order, sold out in 10 minutes.
        load[RoutedId.SliceOf(Away.ProductId)].Openings.Single().OrdersPerSecond.ShouldBe(100 / 2 / 600.0, 0.0001);
    }

    [Fact]
    public async Task Place_WhenAShardExpectsMuch_ChoosesAnother()
    {
        await RunPassAsync();
        await using var control = new SqlConnection(Shards[0]);
        await control.ExecuteAsync(
            "UPDATE Shards SET PlannedOrdersPerSecond = 50 WHERE Name IN (N'control', N'two');");
        var directory = Factory.Services.GetRequiredService<ShardDirectory>();

        // Although it has the most events by the second time.
        (await directory.PlaceAsync(Token)).Shard.Name.ShouldBe("three");
        (await directory.PlaceAsync(Token)).Shard.Name.ShouldBe("three");
    }

    [Fact]
    public async Task Publish_WithAnExpectedNumber_KeepsItUntilItIsChanged()
    {
        (await PublishAsync(Home.ProductId, 500)).ExpectedOrdersPerSecond.ShouldBe(500);

        // Without a body, as before there was one.
        (await SendAsync<ProductResponse>(HttpMethod.Post, $"/api/v1/products/{Home.ProductId}/publish"))
            .ExpectedOrdersPerSecond.ShouldBe(500);
        (await PublishAsync(Home.ProductId, 700)).ExpectedOrdersPerSecond.ShouldBe(700);

        using var refused = await Admin.PostAsJsonAsync(
            $"/api/v1/products/{Home.ProductId}/publish", new PublishProductRequest(0), Token);
        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await refused.Content.ReadAsStringAsync(Token)).ShouldContain("PRODUCT_EXPECTED_ORDERS_INVALID");
    }

    private Task<ProductResponse> PublishAsync(Guid productId, int ordersPerSecond) =>
        SendAsync<ProductResponse>(
            HttpMethod.Post,
            $"/api/v1/products/{productId}/publish",
            new PublishProductRequest(ordersPerSecond));

    /// <summary>What the program does every minute, with the moves after each pass instead of beside it.</summary>
    private async Task<IReadOnlyList<ShardDecision>> RunPassAsync()
    {
        await using var context = On(0);
        var controller = CreateController(context);
        var decisions = await controller.RunPassAsync(Token);

        foreach (var move in await controller.ListMovesAsync(Token))
        {
            await CreateMover().RunAsync(move, Token);
        }

        _clock.Advance(TimeSpan.FromMinutes(1));

        return decisions;
    }

    private async Task RunPassesAsync(int count)
    {
        for (var pass = 0; pass < count; pass++)
        {
            await RunPassAsync();
        }
    }

    private ShardController CreateController(TicketingDbContext context) => new(
        Catalog,
        CreateLifecycle(context),
        CreateMover(),
        _reader ??= new ShardLoadReader(_options, _clock),
        _options,
        _clock,
        NullLogger<ShardController>.Instance);

    private ShardLifecycle CreateLifecycle(TicketingDbContext context) => new(
        Catalog,
        Factory.Services.GetRequiredService<IShardServers>(),
        CreateMover(),
        context,
        Factory.Services.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new ShardPoolOptions { RatedOrdersPerSecond = 100 }),
        _clock,
        NullLogger<ShardLifecycle>.Instance);

    private SliceMover CreateMover() => new(
        Catalog,
        On(0),
        Options.Create(new SliceMoverOptions { GraceMilliseconds = 300, RetryAfterSeconds = 0 }),
        _clock,
        NullLogger<SliceMover>.Instance);

    private async Task<Dictionary<Guid, string>> PlacesAsync(IEnumerable<Event> events)
    {
        await using var control = new SqlConnection(Shards[0]);
        var places = new Dictionary<Guid, string>();

        foreach (var sold in events)
        {
            places[sold.ProductId] = (await control.ExecuteScalarAsync<string>(
                "SELECT ShardName FROM Slices WHERE Id = @Slice;",
                new { Slice = RoutedId.SliceOf(sold.ProductId) }))!;
        }

        return places;
    }

    private async Task<Dictionary<string, ShardState>> StatesAsync()
    {
        await using var context = On(0);

        return (await CreateLifecycle(context).ListAsync(Token)).ToDictionary(s => s.Name, s => s.State);
    }

    /// <summary>What the worker would have done in the meantime.</summary>
    private async Task FinishSendingAsync(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            await using var shard = new SqlConnection(Catalog.Get(name).ConnectionString);
            await shard.ExecuteAsync("UPDATE OutboxMessages SET DispatchedAt = SYSDATETIMEOFFSET();");
            await using var reporting = new SqlConnection(Reporting);
            await reporting.ExecuteAsync(
                "UPDATE ReportingCopies SET CopiedAt = @At WHERE ShardName = @Name;",
                new { At = _clock.GetUtcNow(), Name = name });
        }
    }
}
