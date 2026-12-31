using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Inventory;
using Ticketing.Application.Orders;
using Ticketing.Application.Payments;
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

        await ReconcileAsync();

        // Asserted per order, never on the pass counters: the stale scan is cross-tenant by
        // design, so Examined/Confirmed/Expired/Unavailable include rows this class's other
        // tests left behind in the shared database.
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

        await ReconcileAsync();

        (await ReadOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.Expired);

        FakePaymentGateway.Settle(await ProviderRefOf(order.Id)).ShouldBeFalse(
            "an expired order must not leave a payment the buyer can still complete");

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(0, "nobody paid, so nothing is sold");
        pool.Held.ShouldBe(0);

        await using var context = _fixture.CreateContext(Tenant());

        (await context.Payments.AsNoTracking().SingleAsync(p => p.OrderId == order.Id, Token))
            .Status.ShouldBe(PaymentStatus.Failed);

        var id = order.Id.ToString();
        (await context.OutboxMessages
            .CountAsync(m => m.Type == "order.expired" && m.Payload.Contains(id), Token))
            .ShouldBe(1);
    }

    [Fact]
    public async Task Reconcile_WhileTheUnitsAreStillHeld_LeavesTheBuyerTimeToPay()
    {
        // Older than the grace period, but checkout holds the units for longer than that.
        var order = await CheckoutAsync(quantity: 1);
        await AgeOrderAsync(order.Id, TimeSpan.FromMinutes(12));

        await ReconcileAsync();

        (await ReadOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.PendingPayment);
        FakePaymentGateway.Settle(await ProviderRefOf(order.Id)).ShouldBeTrue("it can still be paid");
    }

    [Fact]
    public async Task Reconcile_WhenTheBuyerPaysJustBeforeTheCancel_ReturnsTheMoney()
    {
        // The provider said "not paid yet", and the payment lands before it is withdrawn. The
        // units have gone, so expiring the order here would keep the money for nothing.
        var order = await CheckoutAsync(quantity: 2);
        var providerRef = await ProviderRefOf(order.Id);
        await LapseHoldsAsync(order.Id);
        await AgeOrderAsync(order.Id, TimeSpan.FromMinutes(30));

        await using var scope = _factory.Services.CreateAsyncScope();
        var gateway = new InterruptingGateway(
            scope.ServiceProvider.GetRequiredService<IPaymentGateway>(),
            providerRef,
            () => Task.FromResult(FakePaymentGateway.Settle(providerRef)),
            duringCancel: true);

        await ReconcileThroughAsync(scope.ServiceProvider, gateway);

        gateway.Interrupted.ShouldBeTrue("the test is only meaningful if the payment got in first");
        gateway.RefundedRefs.ShouldContain(providerRef);
        (await ReadOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.RefundedUnavailable);
    }

    [Fact]
    public async Task Reconcile_WithMoreWaitingBuyersThanABatch_StillReachesAPaidOrder()
    {
        // Oldest first, and these two may not be expired yet. With a batch of one, the paid order
        // is only reached if the pass moves on past them.
        foreach (var age in new[] { 14, 13 })
        {
            var waiting = await CheckoutAsync(quantity: 1);
            await AgeOrderAsync(waiting.Id, TimeSpan.FromMinutes(age));
        }

        var paid = await CheckoutAsync(quantity: 1);
        FakePaymentGateway.Settle(await ProviderRefOf(paid.Id));
        await AgeOrderAsync(paid.Id, TimeSpan.FromMinutes(12));

        await ReconcileAsync(batchSize: 1);

        await ShouldBeConfirmedOnceAsync(paid.Id, tickets: 1);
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

        await ReconcileAsync();

        var stored = await ReadOrderAsync(order.Id);
        stored.Status.ShouldBe(OrderStatus.RefundedUnavailable);

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(0, "the API must not sell units it no longer has");

        await using var context = _fixture.CreateContext(Tenant());
        var payment = await context.Payments.AsNoTracking()
            .SingleAsync(p => p.OrderId == order.Id, Token);

        payment.Status.ShouldBe(PaymentStatus.Refunded, "the buyer gets their money back");

        var refund = await context.Refunds.AsNoTracking()
            .SingleAsync(r => r.OrderId == order.Id, Token);

        refund.Status.ShouldBe(RefundStatus.Succeeded);
        refund.Payments.ShouldHaveSingleItem().SettledAt.ShouldNotBeNull(
            "without it the daily reconciliation reports the refund as unknown");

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

        await ReconcileAsync();

        _factory.TenantOverride!.OrganizationId = _organizationId;

        // Asserted on this order rather than on the pass's counters: the stale scan is
        // deliberately cross-tenant, so Examined and Expired include other tests' rows in a
        // class that shares a database. What matters is what happened to *this* paid order.
        var stored = await ReadOrderAsync(order.Id);

        stored.Status.ShouldBe(
            OrderStatus.Confirmed,
            "a paid order must be confirmed, not expired, when the worker has no tenant");

        stored.ConfirmedAt.ShouldNotBeNull();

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

        await ReconcileAsync();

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

        var afterFirst = await ReadOrderAsync(order.Id);
        afterFirst.Status.ShouldBe(OrderStatus.Confirmed);

        await ReconcileAsync();

        // Deliberately not asserting on ReconciliationResult.Examined. The stale scan ignores
        // query filters, because the worker has no tenant and must see every organization's
        // orders — so Examined counts other tests' rows too, and this class shares a database
        // with no reset between tests. Asserting a global count here passed only while no other
        // case happened to leave a stale pending order, which is a property of test ordering
        // rather than of the reconciler.
        var afterSecond = await ReadOrderAsync(order.Id);

        afterSecond.Status.ShouldBe(OrderStatus.Confirmed);
        afterSecond.ConfirmedAt.ShouldBe(
            afterFirst.ConfirmedAt,
            "a second pass must not re-confirm an order it already confirmed");

        await using var context = _fixture.CreateContext(Tenant());
        var confirmations = await context.OutboxMessages
            .CountAsync(m => m.Type == "order.confirmed", Token);

        confirmations.ShouldBe(1, "exactly one confirmation event, scoped to this test's tenant");
    }

    [Fact]
    public async Task Reconcile_WhenTheWebhookConfirmsMidPass_LeavesTheSaleAloneAndFinishesTheBatch()
    {
        // The reconciler has loaded the order as pending and is asking the provider about it when
        // the late webhook lands and confirms it. The holds are then Converted, so the
        // reconciler's own conversion fails -- which used to read as "the units are gone" and
        // refund a sale that had just succeeded.
        var raced = await CheckoutAsync(quantity: 2);
        var racedRef = await ProviderRefOf(raced.Id);
        FakePaymentGateway.Settle(racedRef);
        await AgeOrderAsync(raced.Id, TimeSpan.FromMinutes(40));

        // Younger, so it is examined after the raced one. It proves the lost race does not
        // poison the rest of the pass.
        var next = await CheckoutAsync(quantity: 1);
        FakePaymentGateway.Settle(await ProviderRefOf(next.Id));
        await AgeOrderAsync(next.Id, TimeSpan.FromMinutes(30));

        await using var scope = _factory.Services.CreateAsyncScope();
        var gateway = new InterruptingGateway(
            scope.ServiceProvider.GetRequiredService<IPaymentGateway>(),
            racedRef,
            () => DeliverWebhookAsync(racedRef));

        await ReconcileThroughAsync(scope.ServiceProvider, gateway);

        gateway.Interrupted.ShouldBeTrue("the test is only meaningful if the webhook got in first");
        gateway.RefundedRefs.ShouldNotContain(racedRef, "money must not move on a healthy sale");

        await ShouldBeConfirmedOnceAsync(raced.Id, tickets: 2);
        await ShouldBeConfirmedOnceAsync(next.Id, tickets: 1);

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(3);
        pool.Held.ShouldBe(0);
    }

    [Fact]
    public async Task Reconcile_WhenACrashLeftTheHoldsConverted_FinishesTheSale()
    {
        // Hold conversion commits on its own connection, before the order is saved. A process
        // that dies between the two leaves a paid order pending with its units already sold to
        // it. Those units are this buyer's, so the sale is completed rather than refunded.
        var order = await CheckoutAsync(quantity: 2);
        FakePaymentGateway.Settle(await ProviderRefOf(order.Id));

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<IInventoryRepository>();

            foreach (var line in (await ReadOrderAsync(order.Id)).Lines)
            {
                (await inventory.ConvertHoldAsync(
                    line.HoldId, _organizationId, DateTimeOffset.UtcNow, Token)).ShouldBeTrue();
            }
        }

        await AgeOrderAsync(order.Id, TimeSpan.FromMinutes(30));

        await ReconcileAsync();

        await ShouldBeConfirmedOnceAsync(order.Id, tickets: 2);

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(2, "the units were counted as sold once, not twice");
        pool.Held.ShouldBe(0);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task ShouldBeConfirmedOnceAsync(Guid orderId, int tickets)
    {
        (await ReadOrderAsync(orderId)).Status.ShouldBe(OrderStatus.Confirmed);

        await using var context = _fixture.CreateContext(Tenant());

        (await context.Payments.AsNoTracking().SingleAsync(p => p.OrderId == orderId, Token))
            .Status.ShouldBe(PaymentStatus.Succeeded);

        (await context.Tickets.CountAsync(t => t.OrderId == orderId, Token)).ShouldBe(tickets);

        var id = orderId.ToString();
        (await context.OutboxMessages
            .CountAsync(m => m.Type == "order.confirmed" && m.Payload.Contains(id), Token))
            .ShouldBe(1);
    }

    private async Task DeliverWebhookAsync(string providerRef)
    {
        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        using var response = await client.SendAsync(request, Token);
        response.IsSuccessStatusCode.ShouldBeTrue();
    }

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    /// <summary>Runs a pass against a watched gateway.</summary>
    /// <remarks>The settlement sends the refunds, so it has to use the watched gateway too.</remarks>
    private static Task<ReconciliationResult> ReconcileThroughAsync(
        IServiceProvider services,
        IPaymentGateway gateway) =>
        ActivatorUtilities
            .CreateInstance<OrderReconciler>(
                services,
                gateway,
                ActivatorUtilities.CreateInstance<RefundSettlement>(services, gateway))
            .ReconcileAsync(TimeSpan.FromMinutes(10), batchSize: 50, maxBatches: 100, Token);

    private async Task<ReconciliationResult> ReconcileAsync(int batchSize = 50)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<OrderReconciler>();

        return await reconciler
            .ReconcileAsync(TimeSpan.FromMinutes(10), batchSize, maxBatches: 100, Token)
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

    /// <summary>
    /// The configured gateway, with something else happening while one payment is being asked about.
    /// </summary>
    private sealed class InterruptingGateway(
        IPaymentGateway inner,
        string providerRef,
        Func<Task> interruption,
        bool duringCancel = false) : IPaymentGateway
    {
        public bool Interrupted { get; private set; }

        public List<string> RefundedRefs { get; } = [];

        public string Provider => inner.Provider;

        public async Task<Result<PaymentStatus>> GetStatusAsync(
            string requestedRef,
            CancellationToken cancellationToken)
        {
            await InterruptAsync(requestedRef, cancelling: false);

            return await inner.GetStatusAsync(requestedRef, cancellationToken);
        }

        public async Task<Result<PaymentStatus>> CancelIntentAsync(
            string requestedRef,
            CancellationToken cancellationToken)
        {
            await InterruptAsync(requestedRef, cancelling: true);

            return await inner.CancelIntentAsync(requestedRef, cancellationToken);
        }

        private async Task InterruptAsync(string requestedRef, bool cancelling)
        {
            if (requestedRef == providerRef && cancelling == duringCancel && !Interrupted)
            {
                await interruption();
                Interrupted = true;
            }
        }

        public Task<Result<RefundResult>> RefundAsync(
            string requestedRef,
            Money amount,
            string idempotencyKey,
            CancellationToken cancellationToken)
        {
            RefundedRefs.Add(requestedRef);

            return inner.RefundAsync(requestedRef, amount, idempotencyKey, cancellationToken);
        }

        public Task<Result<PaymentIntentResult>> CreateIntentAsync(
            Order order,
            string idempotencyKey,
            CancellationToken cancellationToken) =>
            inner.CreateIntentAsync(order, idempotencyKey, cancellationToken);

        public Task<Result<CheckoutSessionResult>> CreateCheckoutSessionAsync(
            Order order,
            CheckoutReturnUrls returnUrls,
            string idempotencyKey,
            CancellationToken cancellationToken) =>
            inner.CreateCheckoutSessionAsync(order, returnUrls, idempotencyKey, cancellationToken);

        public Task<Result<PaymentIntentResult>> CreateTopUpIntentAsync(
            Guid organizationId,
            Guid orderId,
            Money amount,
            string idempotencyKey,
            CancellationToken cancellationToken) =>
            inner.CreateTopUpIntentAsync(
                organizationId, orderId, amount, idempotencyKey, cancellationToken);

        public Task<Result<IReadOnlyList<ProviderSettlement>>> ListSettlementsAsync(
            DateTimeOffset from,
            DateTimeOffset to,
            CancellationToken cancellationToken) =>
            inner.ListSettlementsAsync(from, to, cancellationToken);

        public Result<WebhookEvent> VerifyAndParseWebhook(
            string body,
            IReadOnlyDictionary<string, string> headers) =>
            inner.VerifyAndParseWebhook(body, headers);
    }
}
