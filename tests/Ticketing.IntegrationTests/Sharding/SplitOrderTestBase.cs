using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Orders;
using Ticketing.Application.Payments;
using Ticketing.Application.Reconciliation;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Orders;
using Ticketing.Infrastructure.Payments;
using Ticketing.Infrastructure.Persistence;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>Orders whose events are on two databases, and a way to stop the process while it works.</summary>
public abstract class SplitOrderTestBase : ShardedSalesTestBase
{
    protected SplitOrderTestBase(DatabaseFixture fixture) : base(fixture)
    {
        Factory.ConfigureServices = services => services
            .ConfigureDbContext<TicketingDbContext>(options => options.AddInterceptors(Killer));

        // One buyer here places more orders a minute than any real one may.
        Factory.ConfigurationOverrides["RateLimiting:Enabled"] = "false";
    }

    /// <summary>Stops the process at a chosen point.</summary>
    private protected ProcessKiller Killer { get; } = new();

    /// <summary>The event the order lives with.</summary>
    protected Event Home => Events[1];

    /// <summary>The other event, on another database.</summary>
    protected Event Away => Events[2];

    protected async Task<Guid> CheckOutBothAsync(int quantity) =>
        await CheckoutHelper.CheckoutAsync(Admin, await FillCartAsync(quantity), Token);

    protected async Task<Guid> BuyBothAsync(int quantity)
    {
        var orderId = await CheckOutBothAsync(quantity);
        (await DeliverAsync(await SettleAsync(Home, orderId))).ShouldBe(HttpStatusCode.OK);

        return orderId;
    }

    protected Task<HttpResponseMessage> RefundAsync(Guid orderId, IReadOnlyList<Guid> ticketIds) =>
        PostAsync($"/api/v1/orders/{orderId}/refunds", new RefundRequest(ticketIds, "changed their mind"));

    protected async Task<Guid> FillCartAsync(int quantity)
    {
        var cartId = await OpenCartAsync(Home);
        await CheckoutHelper.AddItemAsync(
            Admin, cartId, Home.SlotId, Home.TicketTypeId, quantity, Token);

        await CheckoutHelper.AddItemAsync(
            Admin, cartId, Away.SlotId, Away.TicketTypeId, quantity, Token);

        return cartId;
    }

    protected async Task<HttpStatusCode> DeliverAsync(string body, TicketingApiFactory? to = null)
    {
        using var provider = (to ?? Factory).CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        using var response = await provider.SendAsync(request, Token);

        return response.StatusCode;
    }

    /// <summary>A copy of the API that cannot reach the other event's database.</summary>
    protected TicketingApiFactory CreateCutOffFactory()
    {
        var broken = new TicketingApiFactory();

        foreach (var (key, value) in Factory.ConfigurationOverrides)
        {
            broken.ConfigurationOverrides[key] = value;
        }

        broken.ConfigurationOverrides["Shards:three"] =
            "Server=127.0.0.1,1;Database=none;User Id=x;Password=x;Connect Timeout=1;TrustServerCertificate=true";

        return broken;
    }

    /// <summary>One pass of the worker's job for tasks on both shards, an hour later and with no tenant.</summary>
    protected async Task RunWorkerAsync(Guid orderId)
    {
        foreach (var shard in new[] { Home, Away })
        {
            await using var scope = await CreateWorkerScopeAsync(shard);
            var due = await scope.ServiceProvider.GetRequiredService<IShardTaskRepository>()
                .ListDueOrdersAsync(DateTimeOffset.UtcNow.AddHours(1), 10_000, Token);

            if (due.Contains(orderId))
            {
                await scope.ServiceProvider.GetRequiredService<ShardTaskContinuation>()
                    .ContinueAsync(orderId, Token);
            }
        }
    }

    /// <summary>The worker's existing pass over refunds that were saved but never sent.</summary>
    protected async Task SendStuckRefundsAsync(Guid orderId)
    {
        await using (var context = On(Home.Shard))
        {
            var aged = await context.Refunds
                .Where(r => r.OrderId == orderId && r.Status == RefundStatus.Pending)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(r => r.CreatedAt, DateTimeOffset.UtcNow.AddHours(-1)), Token);

            if (aged == 0)
            {
                return;
            }
        }

        await using var scope = await CreateWorkerScopeAsync();
        await scope.ServiceProvider.GetRequiredService<ReconciliationService>()
            .RetryStuckRefundsAsync(Token);
    }

    /// <summary>What a background job works with: one shard, by default the order's, and no tenant.</summary>
    protected async Task<AsyncServiceScope> CreateWorkerScopeAsync(Event? near = null)
    {
        var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IShardRouter>()
            .RouteToAsync((near ?? Home).SlotId, Token);

        return scope;
    }

    /// <summary>What the payment provider says went back for an order.</summary>
    protected async Task<decimal> RefundedByProviderAsync(string providerRef)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var ledger = await scope.ServiceProvider.GetRequiredService<IPaymentGateway>()
            .ListSettlementsAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, Token);

        return ledger.Value
            .Where(entry => entry.IsRefund && entry.ProviderRef == providerRef)
            .Sum(entry => entry.Amount.Amount);
    }

    /// <summary>Repeats a scenario, stopped one point later each time, until nothing stops it any more.</summary>
    protected static async Task AtEveryPointAsync(Func<int, string, Task<bool>> scenario)
    {
        var point = 0;

        do
        {
            point++;
            point.ShouldBeLessThan(200, "it should have run out of points by now");
        }
        while (await scenario(point, $"killed at point {point}"));

        // Fewer would mean the killer was not in the way of anything.
        point.ShouldBeGreaterThan(15);
        TestContext.Current.TestOutputHelper?.WriteLine($"{point - 1} points");
    }

    protected async Task<(int Held, int Sold)> StockAsync(Event sold)
    {
        await using var context = On(sold.Shard);
        var pool = await context.InventoryPools.SingleAsync(p => p.SlotId == sold.SlotId, Token);

        return (pool.Held, pool.Sold);
    }
}
