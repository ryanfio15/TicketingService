using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Ticketing.Api.Authentication;
using Ticketing.Application.Orders;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Venues;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Orders;

/// <summary>
/// The purchase pipeline end to end: cart → hold → checkout → payment → confirmation
/// (spec section 9). This is M4's exit criterion.
/// </summary>
/// <remarks>
/// Driven entirely through HTTP against real SQL Server, with the in-memory payment provider
/// standing in for Stripe as CLAUDE.md requires. The provider is faked; nothing else is.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _slotId;
    private Guid _adultId;

    public PurchaseFlowTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        FakePaymentGateway.Reset();
        await SeedAsync();
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Purchase_FromEmptyCartToConfirmedOrder_Succeeds()
    {
        using var client = CreateClient();

        // 1. Open a cart.
        var cart = await CreateCartAsync(client);

        // 2. Add an item, which places a hold.
        var withItem = await AddItemAsync(client, cart.Id, quantity: 2);
        withItem.Items.Count.ShouldBe(1);

        var heldBefore = await ReadPoolAsync();
        heldBefore.Held.ShouldBe(2, "adding to a cart takes the inventory");
        heldBefore.Sold.ShouldBe(0);

        // 3. Check out. 202, because the buyer has not paid yet.
        var checkout = await CheckoutAsync(client, cart.Id);
        checkout.Order.Status.ShouldBe(OrderStatus.PendingPayment);
        checkout.ClientSecret.ShouldNotBeNullOrEmpty("the client needs it for the hosted fields");
        checkout.Order.Lines.Single().Quantity.ShouldBe(2);

        // The breakdown is frozen on the line, read back rather than recomputed.
        checkout.Order.Lines.Single().Breakdown.ShouldNotBeEmpty();

        // 4. The buyer pays at the provider, and 5. the provider calls back.
        await SettleAndNotifyAsync(client, checkout.Order.Id);

        // 6. The order is confirmed and the units are sold, not merely held.
        var confirmed = await GetOrderAsync(client, checkout.Order.Id);
        confirmed.Status.ShouldBe(OrderStatus.Confirmed);
        confirmed.ConfirmedAt.ShouldNotBeNull();
        confirmed.Payment!.Status.ShouldBe(PaymentStatus.Succeeded);

        var afterPool = await ReadPoolAsync();
        afterPool.Sold.ShouldBe(2, "confirmation converts held units to sold");
        afterPool.Held.ShouldBe(0);

        // 7. An order.confirmed event is queued for the worker to publish, in the same
        // transaction as the confirmation (invariant 5).
        await using var context = _fixture.CreateContext(Tenant());
        // Scoped to this test's organization by the query filter, deliberately not
        // IgnoreQueryFilters: every test in this class confirms orders against the same shared
        // container, so a global count would be counting its neighbours' work.
        var queued = await context.OutboxMessages
            .AnyAsync(m => m.Type == "order.confirmed", Token);

        queued.ShouldBeTrue();
    }

    [Fact]
    public async Task Checkout_RetriedWithTheSameIdempotencyKey_ReturnsTheSameOrder()
    {
        // Spec section 9: "Retry with the same Idempotency-Key returns the same order and intent,
        // never a second charge." The single most expensive bug this pipeline could have.
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);
        await AddItemAsync(client, cart.Id, quantity: 1);

        var key = Guid.CreateVersion7().ToString();

        var first = await PostAsync(client, $"/api/v1/carts/{cart.Id}/checkout", key);
        var second = await PostAsync(client, $"/api/v1/carts/{cart.Id}/checkout", key);

        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        second.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        second.Headers.Contains("Idempotency-Replayed").ShouldBeTrue();

        var firstOrder = (await first.Content.ReadTicketingJsonAsync<CheckoutResponse>(Token))!;
        var secondOrder = (await second.Content.ReadTicketingJsonAsync<CheckoutResponse>(Token))!;

        secondOrder.Order.Id.ShouldBe(firstOrder.Order.Id, "a retry must not create a second order");

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Orders.CountAsync(Token)).ShouldBe(1);
    }

    [Fact]
    public async Task Checkout_RetriedWithADifferentKey_StillReturnsTheSameOrder()
    {
        // A client that forgot its key, or a second tab. The cart guard is what stops the same
        // held units being checked out twice.
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);
        await AddItemAsync(client, cart.Id, quantity: 1);

        var first = await CheckoutAsync(client, cart.Id);
        var second = await CheckoutAsync(client, cart.Id);

        second.Order.Id.ShouldBe(first.Order.Id);

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Orders.CountAsync(Token)).ShouldBe(1);
    }

    [Fact]
    public async Task Checkout_WithoutAnIdempotencyKey_Returns400()
    {
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);
        await AddItemAsync(client, cart.Id, quantity: 1);

        using var response = await client.PostAsync(
            new Uri($"/api/v1/carts/{cart.Id}/checkout", UriKind.Relative), content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe("IDEMPOTENCY_KEY_REQUIRED");
    }

    [Fact]
    public async Task Checkout_WithTheSameKeyButADifferentBody_Returns422()
    {
        using var client = CreateClient();
        var key = Guid.CreateVersion7().ToString();

        using var first = await PostJsonAsync(client, "/api/v1/carts", key, new CreateCartRequest("buyer-a"));
        first.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var second = await PostJsonAsync(client, "/api/v1/carts", key, new CreateCartRequest("buyer-b"));

        second.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await second.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe("IDEMPOTENCY_KEY_REUSED");
    }

    [Fact]
    public async Task Webhook_DeliveredTwice_ConfirmsOnceAndSellsTheUnitsOnce()
    {
        // Providers deliver at least once. A second delivery must not convert the holds again.
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);
        await AddItemAsync(client, cart.Id, quantity: 3);
        var checkout = await CheckoutAsync(client, cart.Id);

        var providerRef = await ProviderRefOf(checkout.Order.Id);
        FakePaymentGateway.Settle(providerRef);

        var eventId = "evt_" + Guid.CreateVersion7().ToString("N");
        var body = FakePaymentGateway.WebhookBodyFor(providerRef, eventId);

        (await PostWebhookAsync(body)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PostWebhookAsync(body)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(3, "a redelivered webhook must not sell the units twice");
        pool.Held.ShouldBe(0);

        await using var context = _fixture.CreateContext(Tenant());

        // The inbox row is what makes the redelivery a no-op, so assert on it directly: a
        // duplicate that was recorded but not marked processed would let the work run twice.
        var inboxRows = await context.InboxMessages
            .IgnoreQueryFilters()
            .Where(m => m.EventId == eventId)
            .ToListAsync(Token);

        inboxRows.Count.ShouldBe(1, "the provider's event id is recorded once");
        inboxRows[0].ProcessedAt.ShouldNotBeNull("the first delivery must mark it processed");

        var confirmations = await context.OutboxMessages
            .CountAsync(m => m.Type == "order.confirmed", Token);

        confirmations.ShouldBe(1, "one payment, one confirmation event");
    }

    [Fact]
    public async Task Webhook_WithABadSignature_IsRefusedAndChangesNothing()
    {
        // Without verification, anyone who learns the endpoint could confirm their own order.
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);
        await AddItemAsync(client, cart.Id, quantity: 1);
        var checkout = await CheckoutAsync(client, cart.Id);

        var providerRef = await ProviderRefOf(checkout.Order.Id);
        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(providerRef, "evt_forged");

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(FakePaymentGateway.SignatureHeader, "not-the-right-signature");

        using var response = await client.SendAsync(request, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var order = await GetOrderAsync(client, checkout.Order.Id);
        order.Status.ShouldBe(OrderStatus.PendingPayment, "a forged webhook must confirm nothing");
    }

    [Fact]
    public async Task Webhook_ForADeclinedCard_LeavesTheOrderPendingSoTheBuyerCanRetry()
    {
        // Spec section 9: "Payment Failed; the order stays PendingPayment so the buyer can retry
        // while holds last." Releasing the holds here would hand their seats to someone else
        // while they reach for another card.
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);

        // The fake declines when the total's minor units end in 99. One unit at 25.00 plus
        // 8.875% tax is 27.22, so a decline is driven by a jurisdiction-free venue at 19.99.
        await AddItemAsync(client, cart.Id, quantity: 1, declineTotal: true);
        var checkout = await CheckoutAsync(client, cart.Id);

        var providerRef = await ProviderRefOf(checkout.Order.Id);
        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(providerRef, "evt_" + Guid.CreateVersion7());
        (await PostWebhookAsync(body)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var order = await GetOrderAsync(client, checkout.Order.Id);
        order.Status.ShouldBe(OrderStatus.PendingPayment);
        order.Payment!.Status.ShouldBe(PaymentStatus.Failed);
        order.Payment.FailureReason.ShouldNotBeNullOrEmpty();

        var pool = await ReadPoolAsync();
        pool.Held.ShouldBe(1, "a declined card must not release the buyer's seats");
        pool.Sold.ShouldBe(0);
    }

    [Fact]
    public async Task Checkout_AfterAHoldHasLapsed_IsRefused()
    {
        // The buyer took too long. Selling them something nobody is holding would oversell.
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);
        var withItem = await AddItemAsync(client, cart.Id, quantity: 1);

        await ExpireHoldAsync(withItem.Items[0].HoldId);

        using var response = await PostAsync(
            client, $"/api/v1/carts/{cart.Id}/checkout", Guid.CreateVersion7().ToString());

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe("ORDER_HOLD_LAPSED");
    }

    [Fact]
    public async Task Checkout_WhenThePriceMoved_Returns409PriceChanged()
    {
        // Spec section 9: checkout "returns 409 PRICE_CHANGED with the new quote, instead of
        // silently charging more".
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);
        await AddItemAsync(client, cart.Id, quantity: 1);

        await AddSurchargeRuleAsync();

        using var response = await PostAsync(
            client, $"/api/v1/carts/{cart.Id}/checkout", Guid.CreateVersion7().ToString());

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe("PRICE_CHANGED");
    }

    [Fact]
    public async Task Checkout_AnEmptyCart_Returns409()
    {
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);

        using var response = await PostAsync(
            client, $"/api/v1/carts/{cart.Id}/checkout", Guid.CreateVersion7().ToString());

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task RemoveItem_ReturnsTheUnitsToThePool()
    {
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);
        var withItem = await AddItemAsync(client, cart.Id, quantity: 4);

        (await ReadPoolAsync()).Held.ShouldBe(4);

        using var removed = await client.DeleteAsync(
            new Uri($"/api/v1/carts/{cart.Id}/items/{withItem.Items[0].Id}", UriKind.Relative),
            Token);

        removed.StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ReadPoolAsync()).Held.ShouldBe(0, "removing a line gives the units straight back");
    }

    [Fact]
    public async Task Cart_ForAnotherTenant_Returns404()
    {
        using var client = CreateClient();
        var cart = await CreateCartAsync(client);

        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(), roles: [Roles.BoxOffice]));

        using var response = await stranger.GetAsync(
            new Uri($"/api/v1/carts/{cart.Id}", UriKind.Relative), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Asserts a status and puts the response body in the failure message.
    /// </summary>
    /// <remarks>
    /// A bare status assertion on an HTTP test tells you a request failed and nothing about why.
    /// The body carries the problem document, which is the whole diagnosis.
    /// </remarks>
    private static async Task ShouldBeAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode == expected)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(Token);

        throw new ShouldAssertException(
            $"Expected {expected} but got {response.StatusCode}. Body: {body}");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private HttpClient CreateClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId, roles: [Roles.BoxOffice]));

        return client;
    }

    private static async Task<CartResponse> CreateCartAsync(HttpClient client)
    {
        using var response = await PostJsonAsync(
            client, "/api/v1/carts", Guid.CreateVersion7().ToString(), new CreateCartRequest());

        await ShouldBeAsync(response, HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<CartResponse>(Token))!;
    }

    private async Task<CartResponse> AddItemAsync(
        HttpClient client,
        Guid cartId,
        int quantity,
        bool declineTotal = false)
    {
        if (declineTotal)
        {
            await MakeTotalDeclineAsync();
        }

        using var response = await PostJsonAsync(
            client,
            $"/api/v1/carts/{cartId}/items",
            Guid.CreateVersion7().ToString(),
            new AddCartItemRequest(_slotId, _adultId, quantity));

        await ShouldBeAsync(response, HttpStatusCode.OK);

        return (await response.Content.ReadTicketingJsonAsync<CartResponse>(Token))!;
    }

    private static async Task<CheckoutResponse> CheckoutAsync(HttpClient client, Guid cartId)
    {
        using var response = await PostAsync(
            client, $"/api/v1/carts/{cartId}/checkout", Guid.CreateVersion7().ToString());

        await ShouldBeAsync(response, HttpStatusCode.Accepted);

        return (await response.Content.ReadTicketingJsonAsync<CheckoutResponse>(Token))!;
    }

    private static async Task<OrderResponse> GetOrderAsync(HttpClient client, Guid orderId) =>
        (await client.GetTicketingJsonAsync<OrderResponse>(
            new Uri($"/api/v1/orders/{orderId}", UriKind.Relative), Token))!;

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", key);

        return client.SendAsync(request, Token);
    }

    private static Task<HttpResponseMessage> PostJsonAsync<T>(
        HttpClient client,
        string path,
        string key,
        T body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("Idempotency-Key", key);

        return client.SendAsync(request, Token);
    }

    /// <summary>
    /// Posts a webhook the way a provider does: no bearer token, authenticated only by its
    /// signature.
    /// </summary>
    /// <remarks>
    /// This deliberately ignores the caller's authenticated client and builds its own. Reusing
    /// it sent the provider's callback with an Authorization header carrying org_id, so the
    /// tenant resolved and the hold statements worked — while in production the endpoint is
    /// anonymous, the tenant is Guid.Empty, and conversion matched nothing. Every real payment
    /// would have been refunded as unavailable. The webhook must be exercised exactly as
    /// unauthenticated as it really is.
    /// </remarks>
    private async Task<HttpResponseMessage> PostWebhookAsync(string body)
    {
        using var anonymous = _factory.CreateClient();

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        return await anonymous.SendAsync(request, Token).ConfigureAwait(false);
    }

    private async Task SettleAndNotifyAsync(HttpClient client, Guid orderId)
    {
        var providerRef = await ProviderRefOf(orderId);
        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        using var response = await PostWebhookAsync(body);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private async Task<string> ProviderRefOf(Guid orderId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        return (await context.Payments.AsNoTracking()
            .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
    }

    private async Task<(int Held, int Sold)> ReadPoolAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());
        var pool = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId, Token);

        return (pool.Held, pool.Sold);
    }

    private async Task ExpireHoldAsync(Guid holdId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        await context.Holds
            .Where(h => h.Id == holdId)
            .ExecuteUpdateAsync(set => set.SetProperty(h => h.Status, HoldStatus.Expired), Token);
    }

    private async Task MakeTotalDeclineAsync()
    {
        // Clears the jurisdiction and prices the ticket at 19.99, so the order total ends in the
        // minor units the fake provider declines on. Driving the decline through the price keeps
        // the test on the real HTTP surface rather than reaching into the fake.
        await using var context = _fixture.CreateContext(Tenant());

        await context.Venues
            .Where(v => v.OrganizationId == _organizationId)
            .ExecuteUpdateAsync(set => set.SetProperty(v => v.TaxJurisdiction, (string?)null), Token);

        await context.TicketTypes
            .Where(t => t.Id == _adultId)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.BasePriceAmount, 19.99m), Token);
    }

    private async Task AddSurchargeRuleAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());
        var productId = (await context.Slots.AsNoTracking()
            .SingleAsync(s => s.Id == _slotId, Token)).ProductId;

        var rule = Domain.Pricing.PriceRule.Create(
            _organizationId,
            productId,
            "Late surcharge",
            Domain.Pricing.PricingStage.Fees,
            Domain.Pricing.PriceRuleKind.FixedAmount,
            5m,
            "USD").Value;

        context.PriceRules.Add(rule);
        await context.SaveChangesAsync(Token);
    }

    private async Task SeedAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        var venue = Venue.Create(_organizationId, "Purchase Venue", "America/New_York", 500).Value;
        venue.SetTaxJurisdiction("US-NY");

        var product = Product.Create(
            _organizationId, venue.Id, "Purchase Product", ProductKind.Event, null, 100).Value;

        var start = DateTimeOffset.UtcNow.AddDays(30);
        var slot = Slot.Create(
            _organizationId, product.Id, start, start.AddHours(2), null, start).Value;

        var adult = TicketType.Create(
            _organizationId, product.Id, "ADULT", "Adult",
            Money.Of(25.00m, Currency.Usd), 1, 50).Value;

        var pool = InventoryPool.Open(_organizationId, slot.Id, 100).Value;

        context.Venues.Add(venue);
        context.Products.Add(product);
        context.Slots.Add(slot);
        context.TicketTypes.Add(adult);
        context.InventoryPools.Add(pool);
        await context.SaveChangesAsync(Token);

        _slotId = slot.Id;
        _adultId = adult.Id;
    }

    private sealed record ProblemDocument(string? Code, string? TraceId, int? Status);
}
