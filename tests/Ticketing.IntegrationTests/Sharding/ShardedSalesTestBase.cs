using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Data.SqlClient;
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
using Ticketing.Contracts;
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

/// <summary>Three databases with one event on each, and the steps for selling its tickets.</summary>
/// <param name="fixture">The databases.</param>
public abstract class ShardedSalesTestBase(DatabaseFixture fixture) : IAsyncLifetime
{
    /// <summary>The API host.</summary>
    protected TicketingApiFactory Factory { get; } = new();

    /// <summary>This test's own organization.</summary>
    protected TestTenantContext Tenant { get; } = new() { OrganizationId = Guid.CreateVersion7() };

    /// <summary>Connection strings, the control database first.</summary>
    protected string[] Shards { get; set; } = [];

    /// <summary>Connection string of the reporting database.</summary>
    protected string Reporting { get; private set; } = string.Empty;

    /// <summary>Signed in as an administrator.</summary>
    protected HttpClient Admin { get; private set; } = null!;

    /// <summary>The venue of every event.</summary>
    protected Guid VenueId { get; private set; }

    /// <summary>One event on each shard, in the shards' order.</summary>
    protected Event[] Events { get; private set; } = [];

    public async ValueTask InitializeAsync()
    {
        FakePaymentGateway.Reset();

        var databases = await fixture.GetShardsAsync();
        Shards = databases[..3];
        Reporting = databases[3];
        Factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = Shards[0];
        Factory.ConfigurationOverrides["Shards:two"] = Shards[1];
        Factory.ConfigurationOverrides["Shards:three"] = Shards[2];
        Factory.ConfigurationOverrides["ConnectionStrings:Reporting"] = Reporting;
        await PrepareAsync();

        Admin = CreateClient(Roles.OrgAdmin);
        VenueId = (await SendAsync<VenueResponse>(
            HttpMethod.Post, "/api/v1/venues", new CreateVenueRequest("Hall", "UTC", 5_000))).Id;

        await EvenOutAsync();

        // One at a time, so each counts the one before it.
        var events = new List<Event>();

        for (var number = 0; number < Shards.Length; number++)
        {
            events.Add(await CreateEventAsync($"Event {number}"));
        }

        Events = [.. events.OrderBy(created => created.Shard)];
        Events.Select(created => created.Shard).ShouldBe([0, 1, 2], "these tests need one event on each shard");
    }

    /// <summary>Runs once the databases are there and before the API starts.</summary>
    /// <returns>A task that completes when the API may start.</returns>
    protected virtual Task PrepareAsync() => Task.CompletedTask;

    /// <summary>
    /// Gives every shard as many slices as the fullest one, or a new event would go wherever a test that moved
    /// slices left the fewest. What another test planned for is forgotten for the same reason.
    /// </summary>
    private async Task EvenOutAsync()
    {
        await using var control = new SqlConnection(Shards[0]);
        await control.ExecuteAsync(
            """
            UPDATE Shards SET PlannedOrdersPerSecond = 0, QuietSince = NULL;

            WITH Counted AS (
                SELECT n.Name, (SELECT COUNT(*) FROM Slices s WHERE s.ShardName = n.Name) AS Number
                FROM   (VALUES (N'control'), (N'two'), (N'three')) n (Name))
            INSERT INTO Slices (ShardName, CreatedAt)
            SELECT c.Name, SYSDATETIMEOFFSET()
            FROM   Counted c
                   INNER JOIN GENERATE_SERIES(1, 100000) g
                       ON g.value <= (SELECT MAX(Number) FROM Counted) - c.Number;
            """);
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        Admin.Dispose();
        await Factory.DisposeAsync();
    }

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected sealed record Event(int Shard, Guid ProductId, Guid SlotId, Guid TicketTypeId);

    protected sealed record Barcode(string Token);

    protected TicketingDbContext On(int shard) => DatabaseFixture.CreateContext(Tenant, Shards[shard]);

    protected async Task<int> CountShardsWithAsync(Func<TicketingDbContext, Task<bool>> has)
    {
        var count = 0;

        for (var shard = 0; shard < Shards.Length; shard++)
        {
            await using var context = On(shard);
            count += await has(context) ? 1 : 0;
        }

        return count;
    }

    protected HttpClient CreateClient(string role, Guid? venueId = null, Guid? channelId = null)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                Tenant.OrganizationId, [role], venueId: venueId, channelId: channelId));

        return client;
    }

    protected async Task<Event> CreateEventAsync(string name)
    {
        var product = await SendAsync<ProductResponse>(
            HttpMethod.Post,
            "/api/v1/products",
            new CreateProductRequest(VenueId, name, ProductKind.Event, null, 100));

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

        var slots = await Admin.GetTicketingJsonAsync<Page<SlotResponse>>(
            $"/api/v1/products/{product.Id}/slots", Token);

        for (var shard = 0; shard < Shards.Length; shard++)
        {
            await using var context = On(shard);

            if (await context.Products.AnyAsync(p => p.Id == product.Id, Token))
            {
                return new Event(shard, product.Id, slots!.Items.Single().Id, type.Id);
            }
        }

        throw new InvalidOperationException("The product is on no shard.");
    }

    protected async Task<Guid> OpenCartAsync(Event sold)
    {
        using var response = await PostAsync(
            "/api/v1/carts", new CreateCartRequest(SlotId: sold.SlotId));
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));

        return (await response.Content.ReadTicketingJsonAsync<CartResponse>(Token))!.Id;
    }

    protected async Task<Guid> CheckOutAsync(Event sold, int quantity)
    {
        using var quote = await Admin.PostAsJsonAsync(
            "/api/v1/quotes",
            new QuoteRequest([new QuoteLineRequest(sold.SlotId, sold.TicketTypeId, quantity)]),
            Token);
        quote.StatusCode.ShouldBe(HttpStatusCode.OK);

        var cartId = await OpenCartAsync(sold);
        await CheckoutHelper.AddItemAsync(
            Admin, cartId, sold.SlotId, sold.TicketTypeId, quantity, Token);

        return await CheckoutHelper.CheckoutAsync(Admin, cartId, Token);
    }

    protected async Task<OrderResponse> BuyAsync(Event sold, int quantity)
    {
        var orderId = await CheckOutAsync(sold, quantity);
        await NotifyAsync(await SettleAsync(sold, orderId));

        return await OrderAsync(orderId);
    }

    protected async Task<OrderResponse> OrderAsync(Guid orderId) =>
        (await Admin.GetTicketingJsonAsync<OrderResponse>($"/api/v1/orders/{orderId}", Token))!;

    protected async Task<string> SettleAsync(Event sold, Guid orderId)
    {
        await using var context = On(sold.Shard);
        var providerRef = (await context.Payments.SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
        FakePaymentGateway.Settle(providerRef);

        return FakePaymentGateway.WebhookBodyFor(providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));
    }

    protected async Task NotifyAsync(string body)
    {
        using var provider = Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        using var response = await provider.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    protected async Task OpenGatesAsync(Event sold)
    {
        // The event is a month away; its tickets are made valid now instead of moving the clock.
        await using var context = On(sold.Shard);
        await context.Tickets.Where(t => t.SlotId == sold.SlotId).ExecuteUpdateAsync(
            set => set.SetProperty(t => t.ValidFrom, DateTimeOffset.UtcNow.AddHours(-1)), Token);
    }

    protected async Task<IReadOnlyList<TicketResponse>> TicketsAsync(Guid orderId) =>
        (await Admin.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token))!;

    protected async Task<string> TokenAsync(Guid ticketId) =>
        (await Admin.GetTicketingJsonAsync<Barcode>(
            $"/api/v1/tickets/{ticketId}/barcode", Token))!.Token;

    protected async Task<RedemptionResult> ScanAsync(RedeemRequest scan)
    {
        using var gate = CreateClient(Roles.GateStaff, VenueId);
        using var response = await gate.PostAsJsonAsync("/api/v1/redemptions", scan, Token);

        return (await response.Content.ReadTicketingJsonAsync<RedemptionOutcome>(Token))!.Result;
    }

    protected async Task<List<T>> PageAllAsync<T>(string path)
    {
        var items = new List<T>();
        string? cursor = null;

        do
        {
            var page = await Admin.GetTicketingJsonAsync<Page<T>>(
                $"{path}?limit=1" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"), Token);
            items.AddRange(page!.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return items;
    }

    protected async Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null
                ? null
                : JsonContent.Create(body, options: Ticketing.Contracts.TicketingJson.Options),
        };
        using var response = await Admin.SendAsync(request, Token);
        response.IsSuccessStatusCode.ShouldBeTrue(
            $"{method} {path}: {await response.Content.ReadAsStringAsync(Token)}");

        return (await response.Content.ReadTicketingJsonAsync<T>(Token))!;
    }

    protected async Task<HttpResponseMessage> PostAsync(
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

        return await (client ?? Admin).SendAsync(request, Token);
    }
}
