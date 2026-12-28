using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Channels;
using Ticketing.Application.Common;
using Ticketing.Application.Inventory;
using Ticketing.Application.Orders;
using Ticketing.Application.Pricing;
using Ticketing.Application.Reconciliation;
using Ticketing.Application.Reporting;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>
/// The system on three databases (docs/design/phase2-scale-out.md section 11, step 1).
/// </summary>
/// <remarks>
/// Each test creates three events through the API. A new event goes to the emptiest shard, so there
/// is one on each, and whatever works for only the first of them shows up here.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ShardedSalesTests(DatabaseFixture fixture) : IAsyncLifetime
{
    private readonly TicketingApiFactory _factory = new();
    private readonly TestTenantContext _tenant = new() { OrganizationId = Guid.CreateVersion7() };

    private string[] _shards = [];
    private HttpClient _admin = null!;
    private Guid _venueId;
    private Event[] _events = [];

    public async ValueTask InitializeAsync()
    {
        FakePaymentGateway.Reset();

        _shards = await fixture.GetShardsAsync();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = _shards[0];
        _factory.ConfigurationOverrides["Shards:two"] = _shards[1];
        _factory.ConfigurationOverrides["Shards:three"] = _shards[2];

        _admin = CreateClient(Roles.OrgAdmin);
        _venueId = (await SendAsync<VenueResponse>(
            HttpMethod.Post, "/api/v1/venues", new CreateVenueRequest("Hall", "UTC", 5_000))).Id;

        // One at a time, so each counts the one before it.
        var events = new List<Event>();

        for (var number = 0; number < _shards.Length; number++)
        {
            events.Add(await CreateEventAsync($"Event {number}"));
        }

        _events = [.. events.OrderBy(created => created.Shard)];
    }

    public async ValueTask DisposeAsync()
    {
        _admin.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task CreateProduct_ThreeInARow_LandOnThreeShards()
    {
        _events.Select(created => created.Shard).ShouldBe([0, 1, 2]);

        // And nowhere else: a second copy would be sold separately.
        foreach (var created in _events)
        {
            (await CountShardsWithAsync(context =>
                context.Products.AnyAsync(p => p.Id == created.ProductId, Token))).ShouldBe(1);
        }
    }

    [Fact]
    public async Task Purchase_OnEveryShard_IsConfirmedScannedOnceAndRefunded()
    {
        foreach (var sold in _events)
        {
            var order = await BuyAsync(sold, quantity: 2);

            order.Status.ShouldBe(OrderStatus.Confirmed);

            await using (var context = On(sold.Shard))
            {
                var pool = await context.InventoryPools.SingleAsync(p => p.SlotId == sold.SlotId, Token);
                (pool.Held, pool.Sold).ShouldBe((0, 2));
            }

            (await CountShardsWithAsync(context =>
                context.Orders.AnyAsync(o => o.Id == order.Id, Token))).ShouldBe(1);

            await OpenGatesAsync(sold);
            var tickets = await TicketsAsync(order.Id);
            var token = await TokenAsync(tickets[0].Id);

            (await ScanAsync(new RedeemRequest(token, null, null, "gate-1", "A")))
                .ShouldBe(RedemptionResult.Accepted);
            (await ScanAsync(new RedeemRequest(token, null, null, "gate-1", "A")))
                .ShouldBe(RedemptionResult.AlreadyRedeemed);

            using var refund = await PostAsync(
                $"/api/v1/orders/{order.Id}/refunds", new RefundRequest([tickets[1].Id], "Cannot come"));
            refund.StatusCode.ShouldBe(HttpStatusCode.Created, await refund.Content.ReadAsStringAsync(Token));

            await using var after = On(sold.Shard);
            (await after.InventoryPools.SingleAsync(p => p.SlotId == sold.SlotId, Token)).Sold.ShouldBe(1);
        }
    }

    [Fact]
    public async Task PlaceHold_1000BuyersFor100UnitsOnEveryShard_GrantsExactly100()
    {
        // Straight to the repository, so there is no token to take the organization from.
        await using var factory = new TicketingApiFactory { TenantOverride = _tenant };

        foreach (var (key, value) in _factory.ConfigurationOverrides)
        {
            factory.ConfigurationOverrides[key] = value;
        }

        factory.StartHost();

        foreach (var sold in _events)
        {
            Guid poolId;
            await using (var context = On(sold.Shard))
            {
                poolId = (await context.InventoryPools
                    .SingleAsync(p => p.SlotId == sold.SlotId, Token)).Id;
            }

            var results = await Task.WhenAll(Enumerable.Range(0, 1_000).Select(_ => Task.Run(
                async () =>
                {
                    await using var scope = factory.Services.CreateAsyncScope();

                    await scope.ServiceProvider.GetRequiredService<IShardRouter>()
                        .RouteToAsync(sold.SlotId, Token);

                    var now = DateTimeOffset.UtcNow;
                    var hold = Hold.Place(
                        _tenant.OrganizationId, poolId, sold.SlotId, sold.TicketTypeId, 1, now,
                        now.AddMinutes(5)).Value;

                    return await scope.ServiceProvider.GetRequiredService<IInventoryRepository>()
                        .PlaceHoldAsync(hold, Token);
                },
                Token)));

            results.Count(granted => granted is not null).ShouldBe(100);

            await using var after = On(sold.Shard);
            var pool = await after.InventoryPools.SingleAsync(p => p.Id == poolId, Token);
            pool.Held.ShouldBe(100);
            (await after.Holds.CountAsync(h => h.PoolId == poolId, Token)).ShouldBe(100);
        }
    }

    [Fact]
    public async Task CreateCart_RetriedWithTheSameKey_ReplaysTheSameCartOnEveryShard()
    {
        foreach (var sold in _events)
        {
            var key = Guid.CreateVersion7().ToString();
            var body = new CreateCartRequest(SlotId: sold.SlotId);

            using var first = await PostAsync("/api/v1/carts", body, key);
            using var second = await PostAsync("/api/v1/carts", body, key);

            second.Headers.Contains("Idempotency-Replayed").ShouldBeTrue();
            (await second.Content.ReadTicketingJsonAsync<CartResponse>(Token))!.Id
                .ShouldBe((await first.Content.ReadTicketingJsonAsync<CartResponse>(Token))!.Id);
        }
    }

    [Fact]
    public async Task CreateCart_ForASlotThatDoesNotExist_IsNotFound()
    {
        using var response = await PostAsync(
            "/api/v1/carts", new CreateCartRequest(SlotId: RoutedId.Create(1_000_000)));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AddItem_FromAnotherShard_IsRefusedAndHoldsNothing()
    {
        var cart = await OpenCartAsync(_events[1]);

        using var response = await PostAsync(
            $"/api/v1/carts/{cart}/items",
            new AddCartItemRequest(_events[2].SlotId, _events[2].TicketTypeId, 1));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Token)).ShouldContain(CartErrors.SlotElsewhere.Code);

        await using var context = On(2);
        (await context.Holds.AnyAsync(h => h.SlotId == _events[2].SlotId, Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task Exchange_ToAnotherShard_IsRefusedAndTheTicketsStayValid()
    {
        var order = await BuyAsync(_events[1], quantity: 1);
        var ticket = (await TicketsAsync(order.Id)).Single();

        using var response = await PostAsync(
            $"/api/v1/orders/{order.Id}/exchanges",
            new ExchangeRequest(
                [ticket.Id], _events[2].SlotId, _events[2].TicketTypeId, "Other night"));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Token))
            .ShouldContain(ExchangeErrors.TargetElsewhere.Code);
        (await TicketsAsync(order.Id)).Single().Status.ShouldBe(TicketStatus.Issued);
    }

    [Fact]
    public async Task PaymentWebhook_WithoutTheOrderId_StillFindsThePayment()
    {
        var sold = _events[2];
        var orderId = await CheckOutAsync(sold, quantity: 1);

        var body = JsonNode.Parse(await SettleAsync(sold, orderId))!.AsObject();
        body.Remove("orderId").ShouldBeTrue();

        await NotifyAsync(body.ToJsonString());

        (await OrderAsync(orderId)).Status.ShouldBe(OrderStatus.Confirmed);
    }

    [Fact]
    public async Task Scans_TypedCodesAndABatch_FindTicketsOnEveryShard()
    {
        var scans = new List<OfflineScan>();
        var at = DateTimeOffset.UtcNow;

        foreach (var sold in _events)
        {
            var order = await BuyAsync(sold, quantity: 2);
            await OpenGatesAsync(sold);
            var tickets = await TicketsAsync(order.Id);

            (await ScanAsync(new RedeemRequest(
                null, tickets[0].Code, tickets[0].Version, "gate-1", "A")))
                .ShouldBe(RedemptionResult.Accepted);

            // Twice, and read two ways, so the batch keeps moving between databases and the second
            // scan has to see the first.
            var token = await TokenAsync(tickets[1].Id);
            scans.Add(new OfflineScan(token, null, null, at, "A"));
            scans.Add(new OfflineScan(null, tickets[1].Code, tickets[1].Version, at.AddSeconds(5), "A"));
        }

        scans.Add(new OfflineScan("T1.no.such.token", null, null, at.AddSeconds(2), "A"));

        using var gate = CreateClient(Roles.GateStaff, _venueId);
        using var response = await gate.PostAsJsonAsync(
            "/api/v1/redemptions/batch", new RedeemBatchRequest("gate-2", scans), Token);
        var answer = (await response.Content.ReadTicketingJsonAsync<RedeemBatchResponse>(Token))!;

        answer.Accepted.ShouldBe(3);
        answer.Duplicates.ShouldBe(3);
        answer.Rejected.ShouldBe(1);

        // Each scan is recorded beside its ticket: the typed one, then the pair in the batch.
        foreach (var sold in _events)
        {
            await using var context = On(sold.Shard);
            (await context.Redemptions.CountAsync(
                r => r.OrganizationId == _tenant.OrganizationId, Token)).ShouldBe(3);
        }
    }

    [Fact]
    public async Task Lists_PagedOneAtATime_ReturnEveryShardsRowsOnce()
    {
        var orders = new List<Guid>();

        foreach (var sold in _events)
        {
            orders.Add((await BuyAsync(sold, quantity: 1)).Id);
        }

        (await PageAllAsync<ProductResponse>("/api/v1/products"))
            .Select(product => product.Id).Order()
            .ShouldBe(_events.Select(created => created.ProductId).Order());

        // Newest first, whichever database each is in.
        (await PageAllAsync<OrderResponse>("/api/v1/orders"))
            .Select(order => order.Id)
            .ShouldBe(orders.AsEnumerable().Reverse());
    }

    [Fact]
    public async Task SalesReport_AfterEveryShardIsRolledUp_AddsThemTogether()
    {
        foreach (var sold in _events)
        {
            await BuyAsync(sold, quantity: 2);
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        foreach (var shard in _factory.Services.GetRequiredService<ShardScopes>().All)
        {
            await using var scope = shard.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReportingRepository>()
                .RebuildSalesRollupsAsync(
                    _tenant.OrganizationId, today.AddDays(-1), today.AddDays(1), DateTimeOffset.UtcNow, Token);
        }

        var range = $"from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(1):yyyy-MM-dd}";

        var byDay = await _admin.GetTicketingJsonAsync<ReportResponse<SalesReportRow>>(
            $"/api/v1/reports/sales?{range}&groupBy=Day", Token);
        var byProduct = await _admin.GetTicketingJsonAsync<ReportResponse<SalesReportRow>>(
            $"/api/v1/reports/sales?{range}&groupBy=Product", Token);

        byDay!.Rows.Sum(row => row.Units).ShouldBe(6);
        byDay.Rows.Select(row => row.Key).ShouldBeUnique();
        byProduct!.Rows.Select(row => row.Units).ShouldBe([2, 2, 2]);
    }

    [Fact]
    public async Task PaymentCheck_RunOnce_SeesTheSalesOfEveryShard()
    {
        foreach (var sold in _events)
        {
            await BuyAsync(sold, quantity: 1);
        }

        await using var scope = _factory.Services.CreateAsyncScope();
        var now = DateTimeOffset.UtcNow;

        var result = await scope.ServiceProvider.GetRequiredService<ReconciliationService>()
            .ReconcilePaymentsAsync(now.AddMinutes(-10), now.AddMinutes(10), Token);

        result.Ran.ShouldBeTrue();

        // This organization's sales all match. Other tests' payments are in these databases too, but
        // the fake provider was reset, so only findings of ours mean anything here.
        await using var context = On(0);
        (await context.ReconciliationFindings.CountAsync(Token)).ShouldBe(0);

        // And one the provider never heard of is noticed, on a shard that is not the control database.
        await using (var shard = On(2))
        {
            FakePaymentGateway.HideFromSettlements(
                (await shard.Payments.SingleAsync(Token)).ProviderRef);
        }

        await using var again = _factory.Services.CreateAsyncScope();
        await again.ServiceProvider.GetRequiredService<ReconciliationService>()
            .ReconcilePaymentsAsync(now.AddMinutes(-10), now.AddMinutes(10), Token);
        (await context.ReconciliationFindings.CountAsync(Token)).ShouldBe(1);
    }

    [Fact]
    public async Task Channel_Suspended_StopsSellingOnEveryShardAtOnce()
    {
        var channel = await SendAsync<ChannelResponse>(
            HttpMethod.Post,
            "/api/v1/channels",
            new CreateChannelRequest("Kiosk", "KIOSK", ChannelType.Kiosk));
        await SendAsync<ChannelResponse>(HttpMethod.Post, $"/api/v1/channels/{channel.Id}/activate");

        using var kiosk = CreateClient(Roles.BoxOffice, channelId: channel.Id);

        foreach (var sold in _events)
        {
            using var opened = await PostAsync(
                "/api/v1/carts", new CreateCartRequest(SlotId: sold.SlotId), client: kiosk);
            opened.StatusCode.ShouldBe(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync(Token));
        }

        await SendAsync<ChannelResponse>(HttpMethod.Post, $"/api/v1/channels/{channel.Id}/suspend");

        foreach (var sold in _events)
        {
            using var refused = await PostAsync(
                "/api/v1/carts", new CreateCartRequest(SlotId: sold.SlotId), client: kiosk);
            refused.IsSuccessStatusCode.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task ChannelCatalog_Changed_IsTheSameOnEveryShard()
    {
        var channel = await SendAsync<ChannelResponse>(
            HttpMethod.Post,
            "/api/v1/channels",
            new CreateChannelRequest("Outlet", "OUTLET", ChannelType.Kiosk));

        foreach (Guid[] products in (Guid[][])[
            [_events[0].ProductId, _events[1].ProductId], [_events[2].ProductId]])
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Put, $"/api/v1/channels/{channel.Id}/catalog")
            {
                Content = JsonContent.Create(
                    new SetChannelCatalogRequest(ChannelCatalogMode.ListedOnly, products),
                    options: Ticketing.Api.Serialization.TicketingJson.Options),
            };
            request.Headers.TryAddWithoutValidation("If-Match", channel.ETag);

            using var response = await _admin.SendAsync(request, Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
            channel = (await response.Content.ReadTicketingJsonAsync<ChannelResponse>(Token))!;

            for (var shard = 0; shard < _shards.Length; shard++)
            {
                await using var context = On(shard);
                (await context.Channels.SingleAsync(c => c.Id == channel.Id, Token))
                    .Catalog.Select(entry => entry.ProductId).Order()
                    .ShouldBe(products.Order());
            }
        }
    }

    [Fact]
    public async Task CopyAll_AfterAShardMissedEdits_RepairsIt()
    {
        await using (var shard = On(1))
        {
            await shard.Venues.ExecuteUpdateAsync(
                set => set.SetProperty(v => v.Name, "Out of date"), Token);
        }

        await using (var shard = On(2))
        {
            await shard.Venues.ExecuteDeleteAsync(Token);
        }

        foreach (var shard in _factory.Services.GetRequiredService<ShardScopes>().All)
        {
            await using var scope = shard.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SharedDataCopier>().CopyAllAsync(Token);
        }

        for (var shard = 0; shard < _shards.Length; shard++)
        {
            await using var context = On(shard);
            (await context.Venues.SingleAsync(Token)).Name.ShouldBe("Hall");
        }
    }

    [Fact]
    public async Task EditVenue_WhileAShardIsUnreachable_StillSucceeds()
    {
        await using var factory = new TicketingApiFactory();
        factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = _shards[0];
        factory.ConfigurationOverrides["Shards:two"] = _shards[1];
        factory.ConfigurationOverrides["Shards:three"] =
            "Server=127.0.0.1,1;Database=none;User Id=x;Password=x;Connect Timeout=1;TrustServerCertificate=true";

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = _admin.DefaultRequestHeaders.Authorization;

        using var response = await client.PostAsJsonAsync(
            "/api/v1/venues", new CreateVenueRequest("Annex", "UTC", 50), Token);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        await using var context = On(1);
        (await context.Venues.AnyAsync(v => v.Name == "Annex", Token)).ShouldBeTrue();
    }

    [Fact]
    public async Task RouteTo_WithUnsavedChanges_Throws()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TicketingDbContext>();
        context.Add(Domain.Venues.Venue.Create(_tenant.OrganizationId, "Unsaved", "UTC", 1).Value);

        await Should.ThrowAsync<InvalidOperationException>(() => scope.ServiceProvider
            .GetRequiredService<IShardRouter>().RouteToAsync(_events[1].SlotId, Token));
    }

    [Fact]
    public async Task JobLock_SameJobOnTwoShards_RunsOnBoth()
    {
        var job = $"test-{Guid.CreateVersion7()}";
        var shards = _factory.Services.GetRequiredService<ShardScopes>().All;

        await using var first = shards[0].CreateAsyncScope();
        await using var second = shards[1].CreateAsyncScope();
        await using var rival = shards[1].CreateAsyncScope();

        await using var one = await LockAsync(first, job);
        await using var two = await LockAsync(second, job);

        one.ShouldNotBeNull();
        two.ShouldNotBeNull();
        (await LockAsync(rival, job)).ShouldBeNull("one worker at a time on each shard");
    }

    private static Task<IAsyncDisposable?> LockAsync(AsyncServiceScope scope, string job) =>
        scope.ServiceProvider.GetRequiredService<IJobLock>().TryAcquireAsync(job, Token);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Event(int Shard, Guid ProductId, Guid SlotId, Guid TicketTypeId);

    private sealed record Barcode(string Token);

    private TicketingDbContext On(int shard) => DatabaseFixture.CreateContext(_tenant, _shards[shard]);

    private async Task<int> CountShardsWithAsync(Func<TicketingDbContext, Task<bool>> has)
    {
        var count = 0;

        for (var shard = 0; shard < _shards.Length; shard++)
        {
            await using var context = On(shard);
            count += await has(context) ? 1 : 0;
        }

        return count;
    }

    private HttpClient CreateClient(string role, Guid? venueId = null, Guid? channelId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                _tenant.OrganizationId, [role], venueId: venueId, channelId: channelId));

        return client;
    }

    private async Task<Event> CreateEventAsync(string name)
    {
        var product = await SendAsync<ProductResponse>(
            HttpMethod.Post,
            "/api/v1/products",
            new CreateProductRequest(_venueId, name, ProductKind.Event, null, 100));

        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30);

        await SendAsync<CreateSlotsResponse>(
            HttpMethod.Post,
            $"/api/v1/products/{product.Id}/slots",
            new CreateSlotsRequest(day, day, new TimeOnly(12, 0), new TimeOnly(12, 0), 60, 60, null, null, 0));

        var type = await SendAsync<TicketTypeResponse>(
            HttpMethod.Post,
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("25.00", "USD"), 1, 10));

        await SendAsync<ProductResponse>(HttpMethod.Post, $"/api/v1/products/{product.Id}/publish");

        var slots = await _admin.GetTicketingJsonAsync<Page<SlotResponse>>(
            $"/api/v1/products/{product.Id}/slots", Token);

        for (var shard = 0; shard < _shards.Length; shard++)
        {
            await using var context = On(shard);

            if (await context.Products.AnyAsync(p => p.Id == product.Id, Token))
            {
                return new Event(shard, product.Id, slots!.Items.Single().Id, type.Id);
            }
        }

        throw new InvalidOperationException("The product is on no shard.");
    }

    private async Task<Guid> OpenCartAsync(Event sold)
    {
        using var response = await PostAsync(
            "/api/v1/carts", new CreateCartRequest(SlotId: sold.SlotId));
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));

        return (await response.Content.ReadTicketingJsonAsync<CartResponse>(Token))!.Id;
    }

    private async Task<Guid> CheckOutAsync(Event sold, int quantity)
    {
        using var quote = await _admin.PostAsJsonAsync(
            "/api/v1/quotes",
            new QuoteRequest([new QuoteLineRequest(sold.SlotId, sold.TicketTypeId, quantity)]),
            Token);
        quote.StatusCode.ShouldBe(HttpStatusCode.OK);

        var cartId = await OpenCartAsync(sold);
        await CheckoutHelper.AddItemAsync(
            _admin, cartId, sold.SlotId, sold.TicketTypeId, quantity, Token);

        return await CheckoutHelper.CheckoutAsync(_admin, cartId, Token);
    }

    private async Task<OrderResponse> BuyAsync(Event sold, int quantity)
    {
        var orderId = await CheckOutAsync(sold, quantity);
        await NotifyAsync(await SettleAsync(sold, orderId));

        return await OrderAsync(orderId);
    }

    private async Task<OrderResponse> OrderAsync(Guid orderId) =>
        (await _admin.GetTicketingJsonAsync<OrderResponse>($"/api/v1/orders/{orderId}", Token))!;

    private async Task<string> SettleAsync(Event sold, Guid orderId)
    {
        await using var context = On(sold.Shard);
        var providerRef = (await context.Payments.SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
        FakePaymentGateway.Settle(providerRef);

        return FakePaymentGateway.WebhookBodyFor(providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));
    }

    private async Task NotifyAsync(string body)
    {
        using var provider = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        using var response = await provider.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private async Task OpenGatesAsync(Event sold)
    {
        // The event is a month away; its tickets are made valid now instead of moving the clock.
        await using var context = On(sold.Shard);
        await context.Tickets.Where(t => t.SlotId == sold.SlotId).ExecuteUpdateAsync(
            set => set.SetProperty(t => t.ValidFrom, DateTimeOffset.UtcNow.AddHours(-1)), Token);
    }

    private async Task<IReadOnlyList<TicketResponse>> TicketsAsync(Guid orderId) =>
        (await _admin.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token))!;

    private async Task<string> TokenAsync(Guid ticketId) =>
        (await _admin.GetTicketingJsonAsync<Barcode>(
            $"/api/v1/tickets/{ticketId}/barcode", Token))!.Token;

    private async Task<RedemptionResult> ScanAsync(RedeemRequest scan)
    {
        using var gate = CreateClient(Roles.GateStaff, _venueId);
        using var response = await gate.PostAsJsonAsync("/api/v1/redemptions", scan, Token);

        return (await response.Content.ReadTicketingJsonAsync<RedemptionOutcome>(Token))!.Result;
    }

    private async Task<List<T>> PageAllAsync<T>(string path)
    {
        var items = new List<T>();
        string? cursor = null;

        do
        {
            var page = await _admin.GetTicketingJsonAsync<Page<T>>(
                $"{path}?limit=1" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"), Token);
            items.AddRange(page!.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return items;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null
                ? null
                : JsonContent.Create(body, options: Ticketing.Api.Serialization.TicketingJson.Options),
        };
        using var response = await _admin.SendAsync(request, Token);
        response.IsSuccessStatusCode.ShouldBeTrue(
            $"{method} {path}: {await response.Content.ReadAsStringAsync(Token)}");

        return (await response.Content.ReadTicketingJsonAsync<T>(Token))!;
    }

    private async Task<HttpResponseMessage> PostAsync(
        string path,
        object body,
        string? key = null,
        HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("Idempotency-Key", key ?? Guid.CreateVersion7().ToString());

        return await (client ?? _admin).SendAsync(request, Token);
    }
}
