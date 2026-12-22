using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Ticketing.Api.Authentication;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Orders;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Orders;

/// <summary>
/// Two deliveries of one provider event arriving at once (spec section 9, invariant 5).
/// </summary>
/// <remarks>
/// Written after a real Stripe run answered <c>500</c> to a redelivered
/// <c>payment_intent.succeeded</c>. The inbox's unique index stops the row being inserted twice,
/// but it does not stop two requests both getting past "is this order already confirmed" before
/// either commits — and the loser's UPDATE then matches no rows. A provider that receives a 500
/// redelivers, so this turns one duplicate into an unbounded retry loop.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ConcurrentWebhookDeliveryTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _slotId;
    private Guid _adultId;

    public ConcurrentWebhookDeliveryTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        FakePaymentGateway.Reset();

        var seeded = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token);

        _slotId = seeded.SlotId;
        _adultId = seeded.TicketTypeId;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task TwoDeliveriesOfOneEvent_AtOnce_BothSucceedAndConfirmOnce()
    {
        using var client = CreateClient();

        var cart = await CheckoutHelper.CreateCartAsync(client, Token);
        await CheckoutHelper.AddItemAsync(client, cart, _slotId, _adultId, 2, Token);
        var orderId = await CheckoutHelper.CheckoutAsync(client, cart, Token);

        var providerRef = await ProviderRefOf(orderId);
        FakePaymentGateway.Settle(providerRef);

        // One event id, delivered twice at the same moment, which is what a provider's retry
        // looks like when the first attempt is still in flight.
        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        var deliveries = await Task.WhenAll(
            Task.Run(() => PostWebhookAsync(body), Token),
            Task.Run(() => PostWebhookAsync(body), Token));

        try
        {
            foreach (var delivery in deliveries)
            {
                delivery.StatusCode.ShouldBe(
                    HttpStatusCode.OK,
                    "a duplicate delivery is already-done, not a fault to retry forever");
            }
        }
        finally
        {
            foreach (var delivery in deliveries)
            {
                delivery.Dispose();
            }
        }

        await using var context = _fixture.CreateContext(Tenant());

        var order = await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);
        order.Status.ShouldBe(OrderStatus.Confirmed);

        var tickets = await context.Tickets.CountAsync(t => t.OrderId == orderId, Token);
        tickets.ShouldBe(2, "two units bought is two admissions, however many events arrived");

        var confirmations = await context.OutboxMessages
            .CountAsync(m => m.Type == "order.confirmed", Token);

        confirmations.ShouldBe(1, "one sale is one confirmation event");

        var pool = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId, Token);

        pool.Sold.ShouldBe(2, "the units must not be sold twice");
        pool.Held.ShouldBe(0);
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

    /// <summary>Posts a webhook the way a provider does: signature only, no bearer token.</summary>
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

    private async Task<string> ProviderRefOf(Guid orderId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        return (await context.Payments.AsNoTracking()
            .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
    }
}
