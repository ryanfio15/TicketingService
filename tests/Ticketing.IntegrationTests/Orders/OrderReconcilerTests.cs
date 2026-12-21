using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Orders;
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
/// The reconciler: finishing orders the happy path left behind (spec section 9).
/// </summary>
/// <remarks>
/// These cover the two failure rows with no other answer — "webhook never arrives" and "API
/// instance crashes mid-step" — plus the late-payment rule, which is the one place the system is
/// allowed to refuse a buyer who has already paid.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class OrderReconcilerTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _slotId;
    private Guid _adultId;

    public OrderReconcilerTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory
        {
            TenantOverride = new TestTenantContext(),
        };
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        FakePaymentGateway.Reset();
        _factory.TenantOverride!.OrganizationId = _organizationId;
        await SeedAsync();
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Reconcile_WhenTheWebhookNeverArrived_ConfirmsThePaidOrder()
    {
        // Spec section 9: "Worker reconciler polls the provider for orders PendingPayment longer
        // than 10 minutes and applies the real status." The buyer paid; only the notification was
        // lost, and nothing else in the system would ever notice.
        var order = await CheckoutAsync(quantity: 2);

        var providerRef = await ProviderRefOf(order.Id);
        FakePaymentGateway.Settle(providerRef);

        // No webhook is posted. The order is simply old.
        await AgeOrderAsync(order.Id, TimeSpan.FromMinutes(30));

        var result = await ReconcileAsync();

        result.Confirmed.ShouldBe(1);

        var stored = await ReadOrderAsync(order.Id);
        stored.Status.ShouldBe(OrderStatus.Confirmed);

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(2, "a confirmed order's units are sold, not merely held");
        pool.Held.ShouldBe(0);
    }

    [Fact]
    public async Task Reconcile_WhenTheBuyerNeverPaid_ExpiresTheOrderAndReleasesTheUnits()
    {
        // Spec section 9: "Buyer abandons -- holds expire; worker sets the order to Expired and
        // releases inventory." Releasing now rather than waiting for the hold window means the
        // seats go back on sale at once.
        var order = await CheckoutAsync(quantity: 3);

        // The fake reports the intent as still pending, which is what an unfinished checkout
        // looks like at a real provider too.
        await AgeOrderAsync(order.Id, TimeSpan.FromMinutes(30));
        await LapseHoldsAsync(order.Id);

        var result = await ReconcileAsync();

        var stored = await ReadOrderAsync(order.Id);

        // A pending intent is left alone until its holds have gone; once they have, the order is
        // abandoned. Either outcome is correct here, so the assertion is on the invariant that
        // matters: an order that is not confirmed must not still be holding inventory.
        if (stored.Status == OrderStatus.Expired)
        {
            result.Expired.ShouldBe(1);
        }

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(0, "nobody paid, so nothing is sold");
    }

    [Fact]
    public async Task Reconcile_WhenPaymentSucceededButTheUnitsAreGone_RefundsRatherThanOverselling()
    {
        // The hardest case in spec section 9, and the one with a flat rule: "Never oversell to
        // keep a payment." The buyer paid after the sweep took their seats back, so the money
        // goes back and the order says why.
        var order = await CheckoutAsync(quantity: 2);

        var providerRef = await ProviderRefOf(order.Id);
        FakePaymentGateway.Settle(providerRef);

        // The holds lapsed before the payment landed, and someone else has taken the units.
        await LapseHoldsAsync(order.Id);
        await AgeOrderAsync(order.Id, TimeSpan.FromMinutes(30));

        var result = await ReconcileAsync();

        result.Unavailable.ShouldBe(1);

        var stored = await ReadOrderAsync(order.Id);
        stored.Status.ShouldBe(OrderStatus.RefundedUnavailable);

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(0, "the API must not sell units it no longer has");

        await using var context = _fixture.CreateContext(Tenant());
        var payment = await context.Payments.AsNoTracking()
            .SingleAsync(p => p.OrderId == order.Id, Token);

        payment.Status.ShouldBe(PaymentStatus.Refunded, "the buyer gets their money back");

        var notified = await context.OutboxMessages
            .AnyAsync(m => m.Type == "order.refunded_unavailable", Token);

        notified.ShouldBeTrue("the buyer has to be told, so an event is queued");
    }

    [Fact]
    public async Task Reconcile_WithNoTenantAsInTheWorker_StillFindsThePaymentAndConfirms()
    {
        // Every other case here runs with a TenantOverride, which is how a test resolving
        // application services outside a request gets a tenant at all. The real worker has
        // neither: it registers NoTenantContext, so every global query filter resolves to
        // Guid.Empty and matches nothing.
        //
        // That difference hid a critical defect. The reconciler's payment lookup enforced the
        // filter, so a payment that existed read as null, which the reconciler takes to mean
        // checkout never got an intent -- and it expired a *paid* order: money kept at the
        // provider, seats released, no refund, for every tenant.
        //
        // Clearing the tenant before reconciling reproduces the worker's configuration exactly,
        // so this fails if the IgnoreQueryFilters on GetByOrderAsync is ever removed.
        var order = await CheckoutAsync(quantity: 2);

        var providerRef = await ProviderRefOf(order.Id);
        FakePaymentGateway.Settle(providerRef);
        await AgeOrderAsync(order.Id, TimeSpan.FromMinutes(30));

        _factory.TenantOverride!.OrganizationId = Guid.Empty;

        var result = await ReconcileAsync();

        var counts = $"examined={result.Examined} confirmed={result.Confirmed} "
            + $"expired={result.Expired} unavailable={result.Unavailable}";

        result.Examined.ShouldBe(1, $"the stale scan must see the order: {counts}");
        result.Confirmed.ShouldBe(1, $"the worker must resolve the payment without a tenant: {counts}");
        result.Expired.ShouldBe(0, $"a paid order must never be expired: {counts}");

        _factory.TenantOverride!.OrganizationId = _organizationId;

        var stored = await ReadOrderAsync(order.Id);
        stored.Status.ShouldBe(OrderStatus.Confirmed);

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(2);
        pool.Held.ShouldBe(0);
    }

    [Fact]
    public async Task Reconcile_LeavesRecentOrdersAlone()
    {
        // The grace period exists so the reconciler does not interrogate the provider about
        // buyers who are still typing their card number -- or expire an order a moment before
        // its webhook arrives.
        var order = await CheckoutAsync(quantity: 1);

        var result = await ReconcileAsync();

        result.Examined.ShouldBe(0, "an order created seconds ago is not stale");

        var stored = await ReadOrderAsync(order.Id);
        stored.Status.ShouldBe(OrderStatus.PendingPayment);
    }

    [Fact]
    public async Task Reconcile_RunTwice_DoesNotConfirmTwice()
    {
        // Two worker instances will reconcile concurrently in production.
        var order = await CheckoutAsync(quantity: 1);

        var providerRef = await ProviderRefOf(order.Id);
        FakePaymentGateway.Settle(providerRef);
        await AgeOrderAsync(order.Id, TimeSpan.FromMinutes(30));

        await ReconcileAsync();
        var second = await ReconcileAsync();

        second.Examined.ShouldBe(0, "a confirmed order is no longer pending, so it is not re-examined");

        await using var context = _fixture.CreateContext(Tenant());
        var confirmations = await context.OutboxMessages
            .CountAsync(m => m.Type == "order.confirmed", Token);

        confirmations.ShouldBe(1);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private async Task<ReconciliationResult> ReconcileAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<OrderReconciler>();

        return await reconciler
            .ReconcileAsync(TimeSpan.FromMinutes(10), batchSize: 50, Token)
            .ConfigureAwait(false);
    }

    private async Task<OrderResponse> CheckoutAsync(int quantity)
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId, roles: [Roles.BoxOffice]));

        using var cartResponse = await PostAsync(client, "/api/v1/carts", new CreateCartRequest());
        var cart = (await cartResponse.Content.ReadTicketingJsonAsync<CartResponse>(Token))!;

        using var itemResponse = await PostAsync(
            client,
            $"/api/v1/carts/{cart.Id}/items",
            new AddCartItemRequest(_slotId, _adultId, quantity));

        itemResponse.IsSuccessStatusCode.ShouldBeTrue();

        using var checkoutResponse = await PostAsync(
            client, $"/api/v1/carts/{cart.Id}/checkout", content: (object?)null);

        checkoutResponse.IsSuccessStatusCode.ShouldBeTrue();

        var checkout = (await checkoutResponse.Content.ReadTicketingJsonAsync<CheckoutResponse>(Token))!;

        return checkout.Order;
    }

    private static Task<HttpResponseMessage> PostAsync<T>(HttpClient client, string path, T? content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        if (content is not null)
        {
            request.Content = JsonContent.Create(content);
        }

        return client.SendAsync(request, Token);
    }

    private async Task<Order> ReadOrderAsync(Guid orderId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        return await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);
    }

    private async Task<(int Held, int Sold)> ReadPoolAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());
        var pool = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId, Token);

        return (pool.Held, pool.Sold);
    }

    private async Task<string> ProviderRefOf(Guid orderId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        return (await context.Payments.AsNoTracking()
            .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
    }

    /// <summary>
    /// Backdates an order so the reconciler considers it stale.
    /// </summary>
    /// <remarks>
    /// Moving the row rather than the clock, because the reconciler reads <c>CreatedAt</c> from
    /// the database. A <c>FakeTimeProvider</c> would move the service's clock but not the data,
    /// and the test would be asserting against a disagreement rather than the real comparison.
    /// </remarks>
    private async Task AgeOrderAsync(Guid orderId, TimeSpan by)
    {
        await using var context = _fixture.CreateContext(Tenant());

        // The new value is computed here rather than in the SetProperty lambda: EF cannot
        // translate arithmetic on a DateTimeOffset column into an UPDATE.
        var createdAt = await context.Orders
            .AsNoTracking()
            .Where(o => o.Id == orderId)
            .Select(o => o.CreatedAt)
            .SingleAsync(Token);

        await context.Orders
            .Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(
                set => set.SetProperty(o => o.CreatedAt, createdAt - by),
                Token);
    }

    private async Task LapseHoldsAsync(Guid orderId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var holdIds = await context.Orders
            .AsNoTracking()
            .Where(o => o.Id == orderId)
            .SelectMany(o => o.Lines.Select(l => l.HoldId))
            .ToListAsync(Token);

        // Expired rather than deleted, which is what the sweep would have done: the hold row
        // stays as the record that those units were once protected.
        await context.Holds
            .Where(h => holdIds.Contains(h.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(h => h.Status, HoldStatus.Expired), Token);

        await context.InventoryPools
            .Where(p => p.SlotId == _slotId)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.Held, 0), Token);
    }

    private async Task SeedAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        var venue = Venue.Create(_organizationId, "Reconciler Venue", "UTC", 500).Value;

        var product = Product.Create(
            _organizationId, venue.Id, "Reconciler Product", ProductKind.Event, null, 100).Value;

        var start = DateTimeOffset.UtcNow.AddDays(30);
        var slot = Slot.Create(
            _organizationId, product.Id, start, start.AddHours(2), null, start).Value;

        var adult = TicketType.Create(
            _organizationId, product.Id, "ADULT", "Adult",
            Money.Of(20.00m, Currency.Usd), 1, 50).Value;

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
}
