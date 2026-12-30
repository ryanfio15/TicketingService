using System.Net;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Inventory;
using Ticketing.Application.Orders;
using Ticketing.Application.Pricing;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Sharding;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>A database sells only the events it owns, whatever anybody remembers (ADR 0023).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SliceOwnershipTests(DatabaseFixture fixture) : ShardedSalesTestBase(fixture)
{
    private Event Sold => Events[2];

    [Fact]
    public async Task SliceMap_ForEveryTable_SaysWhichSliceItsRowsBelongTo()
    {
        await using var context = On(0);

        foreach (var entity in context.Model.GetEntityTypes().Where(entity => !entity.IsOwned()))
        {
            var places = new[] { SliceMap.ById, SliceMap.ByColumn, SliceMap.Shared }
                .Count(types => types.Contains(entity.ClrType));
            places.ShouldBe(1, $"{entity.ClrType.Name} has to be in exactly one list of SliceMap.");

            (entity.FindProperty(SliceMap.Column) is not null && entity.ClrType != typeof(SliceOwnership)
                    && entity.ClrType != typeof(SliceMove))
                .ShouldBe(SliceMap.ByColumn.Contains(entity.ClrType), entity.ClrType.Name);
        }
    }

    [Fact]
    public async Task SliceOf_InSql_ReadsTheSameSliceAsTheCode()
    {
        await using var connection = new SqlConnection(Shards[0]);

        Guid[] ids =
        [
            RoutedId.Create(1), RoutedId.Create(2), RoutedId.Create(255), RoutedId.Create(70_000),
            RoutedId.Create(int.MaxValue), Guid.NewGuid(), Guid.CreateVersion7(), Guid.Empty,
            Guid.Parse("01890a5d-ac96-874b-bcce-b302ffffffff"),
        ];

        foreach (var id in ids)
        {
            (await connection.ExecuteScalarAsync<int>("SELECT dbo.SliceOf(@id);", new { id }))
                .ShouldBe(RoutedId.SliceOf(id), id.ToString());
        }
    }

    [Theory]
    [InlineData("Frozen")]
    [InlineData("Moved")]
    [InlineData("Arriving")]
    public async Task EveryKindOfWrite_WhenTheShardMayNotSell_IsRefusedAndChangesNothing(string state)
    {
        var order = await BuyAsync(Sold, quantity: 2);
        var ticket = (await TicketsAsync(order.Id))[0];
        await OpenGatesAsync(Sold);
        var pool = await PoolAsync();
        await CheckoutHelper.AddItemAsync(
            Admin, await OpenCartAsync(Sold), Sold.SlotId, Sold.TicketTypeId, 1, Token);
        var hold = await On1Async(c => c.Holds
            .Where(h => h.SlotId == Sold.SlotId && h.Status == HoldStatus.Active).Select(h => h.Id).SingleAsync(Token));
        var code = await On1Async(c => c.Tickets.Where(t => t.Id == ticket.Id).Select(t => t.Code).SingleAsync(Token));
        var version = await On1Async(c => c.Tickets.Where(t => t.Id == ticket.Id).Select(t => t.Version).SingleAsync(Token));
        var before = await FingerprintAsync();
        var now = DateTimeOffset.UtcNow;

        var writes = new Dictionary<string, Func<IServiceProvider, Task>>
        {
            ["place hold"] = s => Inventory(s).PlaceHoldAsync(
                Hold.Place(Tenant.OrganizationId, pool.Id, Sold.SlotId, Sold.TicketTypeId, 1, now, now.AddMinutes(5)).Value,
                Token),
            ["release hold"] = s => Inventory(s).ReleaseHoldAsync(hold, Tenant.OrganizationId, Token),
            ["convert hold"] = s => Inventory(s).ConvertHoldAsync(hold, Tenant.OrganizationId, now, Token),
            ["extend hold"] = s => Inventory(s).ExtendHoldAsync(hold, now.AddHours(1), now, Token),
            ["return units"] = s => Inventory(s).ReturnSoldUnitsAsync(hold, Tenant.OrganizationId, 1, Token),
            ["allotment"] = s => Inventory(s).SetAllotmentAsync(
                RoutedId.CreateBeside(Sold.SlotId), Sold.SlotId, Guid.CreateVersion7(), 5, true, null, Token),
            ["capacity"] = s => Inventory(s).SetCapacityAsync(
                pool.Id,
                50,
                AuditEntry.Record(Tenant.OrganizationId, "me", "InventoryPool", pool.Id.ToString(), "Resized", now).Value,
                Token),
            ["promo code"] = s => s.GetRequiredService<IPromoCodeStore>().TryConsumeAsync(
                RoutedId.CreateBeside(Sold.ProductId), order.Id, "X", null, now, Token),
            ["new row"] = async s =>
            {
                s.GetRequiredService<TicketingDbContext>().AuditEntries.Add(AuditEntry.Record(
                    Tenant.OrganizationId, "me", "Order", order.Id.ToString(), "Tested", now).Value);
                await s.GetRequiredService<IUnitOfWork>().SaveChangesAsync(Token);
            },
        };

        if (state == "Frozen")
        {
            // A ticket that is hidden cannot be found, let alone used. One that is frozen can.
            writes["scan"] = s => s.GetRequiredService<ITicketRedemptionRepository>()
                .TryRedeemAsync(code, version, VenueId, now, Token);
            writes["changed row"] = async s =>
            {
                var context = s.GetRequiredService<TicketingDbContext>();
                context.Entry(await context.Products.SingleAsync(p => p.Id == Sold.ProductId, Token))
                    .Property(p => p.Name).IsModified = true;
                await context.SaveChangesAsync(Token);
            };
            writes["changed line"] = async s =>
            {
                var context = s.GetRequiredService<TicketingDbContext>();
                var line = (await context.Orders.SingleAsync(o => o.Id == order.Id, Token)).Lines.First();
                context.Entry(line).Property(l => l.Quantity).IsModified = true;
                await context.SaveChangesAsync(Token);
            };
        }

        foreach (var (name, write) in writes)
        {
            // Routed before the move began, as a request that was already running is.
            await SetStateAsync("Owned");
            await using var scope = CreateScope();
            await scope.ServiceProvider.GetRequiredService<IShardRouter>().RouteToAsync(Sold.SlotId, Token);
            await SetStateAsync(state);

            var refused = await Should.ThrowAsync<Exception>(() => write(scope.ServiceProvider), name);
            SliceMovingException.IsCauseOf(refused).ShouldBeTrue($"{name}: {refused}");
        }

        await SetStateAsync("Owned");
        (await FingerprintAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task Requests_WhileTheEventIsFrozen_WaitAndThenSucceed()
    {
        await SetStateAsync("Frozen");
        await Task.Delay(ShardDirectory.ConfirmedFor * 2, Token);

        var waiting = CheckOutAsync(Sold, quantity: 1);
        await Task.Delay(TimeSpan.FromSeconds(1), Token);
        waiting.IsCompleted.ShouldBeFalse();
        await SetStateAsync("Owned");

        (await OrderAsync(await waiting)).Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task Requests_WhenAFreezeNeverEnds_AnswerThatTheEventIsMoving()
    {
        await SetStateAsync("Frozen");
        await Task.Delay(ShardDirectory.ConfirmedFor * 2, Token);

        using var response = await Admin.GetAsync(
            new Uri($"/api/v1/products/{Sold.ProductId}", UriKind.Relative), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.ShouldNotBeNull();
        (await response.Content.ReadAsStringAsync(Token)).ShouldContain(SliceErrors.Moving.Code);
        await SetStateAsync("Owned");
    }

    [Fact]
    public async Task Requests_AfterTheEventMoved_GoToTheNewShardWithoutARestart()
    {
        var product = new Uri($"/api/v1/products/{Sold.ProductId}", UriKind.Relative);
        (await Admin.GetAsync(product, Token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await SetStateAsync("Moved");
        await using (var there = new SqlConnection(Shards[1]))
        {
            await there.ExecuteAsync(
                "INSERT INTO SliceOwnership VALUES (@Slice, N'Owned', 2, SYSDATETIMEOFFSET());", new { Slice });
        }

        await using (var control = new SqlConnection(Shards[0]))
        {
            await control.ExecuteAsync("UPDATE Slices SET ShardName = N'two' WHERE Id = @Slice;", new { Slice });
        }

        await Task.Delay(ShardDirectory.ConfirmedFor * 2, Token);

        // Its rows were not copied by this test, so the right shard has none.
        (await Admin.GetAsync(product, Token)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await using var scope = CreateScope();
        await scope.ServiceProvider.GetRequiredService<IShardRouter>().RouteToAsync(Sold.SlotId, Token);
        scope.ServiceProvider.GetRequiredService<ShardSession>().Current.Name.ShouldBe("two");
    }

    [Fact]
    public async Task Jobs_WhenTheEventMovedAway_LeaveItsOldRowsAlone()
    {
        var cart = await OpenCartAsync(Sold);
        await CheckoutHelper.AddItemAsync(Admin, cart, Sold.SlotId, Sold.TicketTypeId, 3, Token);
        var orderId = await CheckOutAsync(Sold, quantity: 1);
        var later = DateTimeOffset.UtcNow.AddHours(2);

        await SetStateAsync("Moved");
        await RunSweepsAsync();

        // Seen without the filter: another slice is asked for by name.
        await SetStateAsync("Owned");
        (await PoolAsync()).Held.ShouldBe(4);

        await SetStateAsync("Frozen");
        await RunSweepsAsync();
        (await PoolAsync()).Held.ShouldBe(4);

        await SetStateAsync("Owned");
        await using (var scope = await WorkerScopeAsync())
        {
            (await scope.ServiceProvider.GetRequiredService<IOrderRepository>()
                .ListStalePendingAsync(later, null, 10_000, Token)).ShouldContain(o => o.Id == orderId);
            await Inventory(scope.ServiceProvider).ExpireHoldsAsync(later, 10_000, Token);
        }

        (await PoolAsync()).Held.ShouldBe(0);

        async Task RunSweepsAsync()
        {
            await using var scope = await WorkerScopeAsync();
            await Inventory(scope.ServiceProvider).ExpireHoldsAsync(later, 10_000, Token);
            await Inventory(scope.ServiceProvider).ReleaseDueAllotmentsAsync(later, 10_000, Token);

            var isFrozen = await StateAsync() == "Frozen";
            (await scope.ServiceProvider.GetRequiredService<IOrderRepository>()
                .ListStalePendingAsync(later, null, 10_000, Token)).Any(o => o.Id == orderId).ShouldBe(isFrozen);
            (await scope.ServiceProvider.GetRequiredService<ICartRepository>()
                .ListStaleOpenAsync(later, 10_000, Token)).Any(c => c.Id == cart).ShouldBe(isFrozen);
        }
    }

    [Fact]
    public async Task Freezing_WhileAWriteIsRunning_WaitsForItsCommit()
    {
        await using var scope = CreateScope();
        await scope.ServiceProvider.GetRequiredService<IShardRouter>().RouteToAsync(Sold.SlotId, Token);
        var context = scope.ServiceProvider.GetRequiredService<TicketingDbContext>();

        await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Token);
            context.AuditEntries.Add(AuditEntry.Record(
                Tenant.OrganizationId, "me", "Slot", Sold.SlotId.ToString(), "Tested", DateTimeOffset.UtcNow).Value);
            await context.SaveChangesAsync(Token);

            var freezing = SetStateAsync("Frozen");
            await Task.Delay(500, Token);
            freezing.IsCompleted.ShouldBeFalse();

            await transaction.CommitAsync(Token);
            await freezing;
        });

        (await StateAsync()).ShouldBe("Frozen");

        // The sweeps of the tests that share this database wait for it.
        await SetStateAsync("Owned");
    }

    [Fact]
    public async Task Sale_OnAnotherShard_MarksWhatItWritesWithTheEventsSlice()
    {
        var order = await BuyAsync(Sold, quantity: 1);
        await OpenGatesAsync(Sold);
        await ScanAsync(new RedeemRequest(
            await TokenAsync((await TicketsAsync(order.Id)).Single().Id), null, null, "gate-1", "A"));

        await using var connection = new SqlConnection(Shards[2]);
        var organization = new { Tenant.OrganizationId, Slice };

        foreach (var table in new[] { "OutboxMessages", "IdempotencyRecords", "Redemptions" })
        {
            (await connection.QueryAsync<int>(
                $"SELECT SliceId FROM {table} WHERE OrganizationId = @OrganizationId;", organization))
                .ShouldAllBe(slice => slice == Slice, table);
            (await connection.ExecuteScalarAsync<int>(
                $"SELECT COUNT(*) FROM {table} WHERE SliceId = @Slice;", organization))
                .ShouldBeGreaterThan(0, table);
        }

        (await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM InboxMessages WHERE SliceId = @Slice;", organization)).ShouldBe(1);
    }

    private int Slice => RoutedId.SliceOf(Sold.ProductId);

    private static IInventoryRepository Inventory(IServiceProvider services) =>
        services.GetRequiredService<IInventoryRepository>();

    /// <summary>A scope of the API, acting for this test's organization.</summary>
    private AsyncServiceScope CreateScope()
    {
        var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext =
            new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                    [new System.Security.Claims.Claim("org_id", Tenant.OrganizationId.ToString())], "test")),
            };

        return scope;
    }

    private Task<AsyncServiceScope> WorkerScopeAsync() =>
        Task.FromResult(Factory.Services.GetRequiredService<ShardScopes>().All
            .Single(shard => shard.Name == "three").CreateAsyncScope());

    private async Task SetStateAsync(string state)
    {
        await using var connection = new SqlConnection(Shards[2]);
        (await connection.ExecuteAsync(
            "UPDATE SliceOwnership SET State = @state WHERE SliceId = @Slice;", new { state, Slice })).ShouldBe(1);
    }

    private async Task<string?> StateAsync()
    {
        await using var connection = new SqlConnection(Shards[2]);

        return await connection.ExecuteScalarAsync<string>(
            "SELECT State FROM SliceOwnership WHERE SliceId = @Slice;", new { Slice });
    }

    private async Task<T> On1Async<T>(Func<TicketingDbContext, Task<T>> read)
    {
        await using var context = On(2);

        return await read(context);
    }

    private Task<InventoryPool> PoolAsync() =>
        On1Async(c => c.InventoryPools.AsNoTracking().SingleAsync(p => p.SlotId == Sold.SlotId, Token));

    /// <summary>Changes when any row of this organization on the shard does.</summary>
    private async Task<string> FingerprintAsync()
    {
        await using var connection = new SqlConnection(Shards[2]);

        return (await connection.ExecuteScalarAsync<string>(
            """
            SELECT CONCAT_WS('/',
                (SELECT CONCAT(COUNT(*), '-', SUM(Capacity), '-', SUM(Held), '-', SUM(Sold))
                 FROM InventoryPools WHERE OrganizationId = @Id),
                (SELECT STRING_AGG(CONCAT(Status, ExpiresAt), ',') WITHIN GROUP (ORDER BY Id)
                 FROM Holds WHERE OrganizationId = @Id),
                (SELECT SUM(RedemptionCount) FROM Tickets WHERE OrganizationId = @Id),
                (SELECT COUNT(*) FROM AuditEntries WHERE OrganizationId = @Id));
            """,
            new { Id = Tenant.OrganizationId }))!;
    }
}
