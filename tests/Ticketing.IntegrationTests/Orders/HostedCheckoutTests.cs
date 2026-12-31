using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Ticketing.Api.Authentication;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Orders;

/// <summary>
/// Checking out onto the payment provider's own hosted page (ADR 0032).
/// </summary>
/// <remarks>
/// <para>
/// Two things are under test, and the second matters more. One, that a caller asking for a hosted
/// page gets a URL to send a shopper to and that paying there confirms the order exactly as the
/// embedded surface does — which is the feature. Two, that a return URL nobody configured is
/// refused, which is the part capable of turning a payment flow into a phishing surface.
/// </para>
/// <para>
/// The provider is the in-memory fake, as CLAUDE.md requires. Its hosted page is a string rather
/// than a page, which is enough: what this suite can prove is what the API asked the provider for
/// and what it did with the answer.
/// </para>
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class HostedCheckoutTests : IAsyncLifetime
{
    private const string Storefront = "https://tickets.test";
    private const string SuccessUrl = $"{Storefront}/order";
    private const string CancelUrl = $"{Storefront}/cart";

    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _slotId;
    private Guid _ticketTypeId;

    public HostedCheckoutTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;

        // Configured exactly as a deployment configures it, rather than by substituting the options
        // type: ADR 0007 forbids a test standing in for host configuration, and the binding of an
        // array from configuration is part of what has to work.
        _factory.ConfigurationOverrides["Checkout:AllowedReturnOrigins:0"] = Storefront;
    }

    public async ValueTask InitializeAsync()
    {
        FakePaymentGateway.Reset();

        var seeded = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token);

        _slotId = seeded.SlotId;
        _ticketTypeId = seeded.TicketTypeId;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Checkout_AskingForAHostedPage_AnswersAUrlAndNoClientSecret()
    {
        using var client = CreateClient();
        var cartId = await BasketAsync(client);

        var checkout = await CheckoutAsync(client, cartId, new CheckoutRequest(SuccessUrl, CancelUrl));

        checkout.RedirectUrl.ShouldNotBeNullOrWhiteSpace();

        // The point of the whole decision: no card field, and nothing that could make one, reaches
        // the caller. A client secret here would mean the API still expected somebody to collect a
        // card themselves (invariant 6, ADR 0032 decision 1).
        checkout.ClientSecret.ShouldBeNull();

        // Both URLs were passed on. The fake echoes them, which is how a test can tell that the
        // ones it sent are the ones a shopper would be returned to.
        checkout.RedirectUrl.ShouldStartWith(FakePaymentGateway.HostedPageOrigin);
        checkout.RedirectUrl.ShouldContain(Uri.EscapeDataString(SuccessUrl));
        checkout.RedirectUrl.ShouldContain(Uri.EscapeDataString(CancelUrl));

        checkout.Order.Status.ShouldBe(OrderStatus.PendingPayment);
    }

    [Fact]
    public async Task Checkout_AskingForAHostedPage_ThenPaid_ConfirmsTheOrderAndIssuesTickets()
    {
        // The surface must change nothing after the money moves. The same webhook, the same
        // confirmation, the same issuance inside it (spec section 9 step 6), the same units sold.
        using var client = CreateClient();
        var cartId = await BasketAsync(client, quantity: 2);

        var checkout = await CheckoutAsync(client, cartId, new CheckoutRequest(SuccessUrl, CancelUrl));
        var orderId = checkout.Order.Id;

        var providerRef = await ProviderRefAsync(orderId);

        // The shopper paying on the provider's page. The fake has to be told the money moved
        // before it will describe the payment as succeeded, exactly as the embedded flow's tests
        // do -- a webhook built for a still-pending intent reads as a decline, which is correct of
        // the fake and was the first version of this test being wrong.
        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(providerRef, "evt_" + Guid.CreateVersion7());

        (await PostWebhookAsync(body)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var order = await ReadOrderAsync(client, orderId);
        order.Status.ShouldBe(OrderStatus.Confirmed);

        var pool = await ReadPoolAsync();
        pool.Sold.ShouldBe(2, "a hosted payment sells the units like any other");
        pool.Held.ShouldBe(0);

        using var tickets = await client.GetAsync(
            new Uri($"/api/v1/orders/{orderId}/tickets", UriKind.Relative), Token);

        tickets.StatusCode.ShouldBe(HttpStatusCode.OK);

        var issued = await tickets.Content
            .ReadTicketingJsonAsync<IReadOnlyList<TicketResponse>>(Token);

        issued!.Count.ShouldBe(2, "the tickets are issued in the confirming transaction");
    }

    [Fact]
    public async Task Checkout_WithAReturnUrlAtAnotherOrigin_Is422AndLeavesTheBasketAlone()
    {
        // The refusal that matters. Whoever holds this channel's credentials must not be able to
        // point a payment's return at a site they control.
        using var client = CreateClient();
        var cartId = await BasketAsync(client);

        using var response = await SendCheckoutAsync(
            client, cartId, new CheckoutRequest("https://attacker.test/order", CancelUrl));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemCode>(Token);
        problem!.Code.ShouldBe("PAYMENT_RETURN_URL_NOT_ALLOWED");

        // Nothing was spent on a request that could never have succeeded: no order, and the units
        // are still held for the shopper rather than released or sold.
        var cart = await ReadCartAsync(client, cartId);
        cart.Status.ShouldBe(CartStatus.Open);
        cart.OrderId.ShouldBeNull();

        var pool = await ReadPoolAsync();
        pool.Held.ShouldBe(1);
        pool.Sold.ShouldBe(0);
    }

    [Fact]
    public async Task Checkout_WithOnlyOneOfTheTwoUrls_Is422()
    {
        // Both or neither. A hosted page with nowhere to send somebody who changes their mind
        // strands them at the provider, holding an order this storefront never mentions again.
        using var client = CreateClient();
        var cartId = await BasketAsync(client);

        using var response = await SendCheckoutAsync(
            client, cartId, new CheckoutRequest(SuccessUrl, CancelUrl: null));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Checkout_WithNoBodyAtAll_StillAnswersAClientSecret()
    {
        // The shape every existing caller uses, which this change must not have taken away.
        using var client = CreateClient();
        var cartId = await BasketAsync(client);

        var checkout = await CheckoutAsync(client, cartId, request: null);

        checkout.ClientSecret.ShouldNotBeNullOrWhiteSpace();
        checkout.RedirectUrl.ShouldBeNull();
    }

    [Fact]
    public async Task Checkout_AskedTwiceForAHostedPage_ReachesOneOrderAndOnePayment()
    {
        // A shopper who presses pay twice, or whose first response was lost. Two payable pages for
        // one order is the outcome worth preventing: the buyer could pay both.
        using var client = CreateClient();
        var cartId = await BasketAsync(client);

        var first = await CheckoutAsync(client, cartId, new CheckoutRequest(SuccessUrl, CancelUrl));
        var second = await CheckoutAsync(client, cartId, new CheckoutRequest(SuccessUrl, CancelUrl));

        second.Order.Id.ShouldBe(first.Order.Id);

        await using var context = _fixture.CreateContext(Tenant());

        var payments = await context.Payments
            .Where(payment => payment.OrderId == first.Order.Id)
            .ToListAsync(Token);

        payments.Count.ShouldBe(1, "one order has one payment, however many times pay is pressed");
    }

    /// <summary>Opens a cart and holds some units in it.</summary>
    private async Task<Guid> BasketAsync(HttpClient client, int quantity = 1)
    {
        var cartId = await CheckoutHelper.CreateCartAsync(client, Token);

        await CheckoutHelper.AddItemAsync(client, cartId, _slotId, _ticketTypeId, quantity, Token);

        return cartId;
    }

    private static async Task<CheckoutResponse> CheckoutAsync(
        HttpClient client,
        Guid cartId,
        CheckoutRequest? request)
    {
        using var response = await SendCheckoutAsync(client, cartId, request);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var checkout = await response.Content.ReadTicketingJsonAsync<CheckoutResponse>(Token);

        return checkout!;
    }

    private static async Task<HttpResponseMessage> SendCheckoutAsync(
        HttpClient client,
        Guid cartId,
        CheckoutRequest? request)
    {
        var message = new HttpRequestMessage(
            HttpMethod.Post, $"/api/v1/carts/{cartId}/checkout");

        if (request is not null)
        {
            message.Content = JsonContent.Create(request);
        }

        message.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return await client.SendAsync(message, Token).ConfigureAwait(false);
    }

    private static async Task<CartResponse> ReadCartAsync(HttpClient client, Guid cartId)
    {
        using var response = await client.GetAsync(
            new Uri($"/api/v1/carts/{cartId}", UriKind.Relative), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content.ReadTicketingJsonAsync<CartResponse>(Token))!;
    }

    private static async Task<OrderResponse> ReadOrderAsync(HttpClient client, Guid orderId)
    {
        using var response = await client.GetAsync(
            new Uri($"/api/v1/orders/{orderId}", UriKind.Relative), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content.ReadTicketingJsonAsync<OrderResponse>(Token))!;
    }

    /// <summary>The payment reference stored against an order.</summary>
    /// <remarks>
    /// Read from the database rather than from the checkout answer, because the answer deliberately
    /// does not carry it: what is stored must be the payment intent's reference and not the hosted
    /// page's, or every later step — the webhook, the reconciler, refunds — would be looking up the
    /// wrong thing (ADR 0032 decision 2). The webhook below then proves it really is the one the
    /// provider talks about.
    /// </remarks>
    private async Task<string> ProviderRefAsync(Guid orderId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var payment = await context.Payments
            .AsNoTracking()
            .FirstAsync(each => each.OrderId == orderId, Token);

        return payment.ProviderRef;
    }

    private async Task<InventoryPool> ReadPoolAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        return await context.InventoryPools
            .AsNoTracking()
            .FirstAsync(pool => pool.SlotId == _slotId, Token);
    }

    /// <summary>Posts a webhook the way a provider does: anonymous, signed.</summary>
    private async Task<HttpResponseMessage> PostWebhookAsync(string body)
    {
        using var anonymous = _factory.CreateClient();

        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        return await anonymous.SendAsync(request, Token).ConfigureAwait(false);
    }

    /// <summary>The one member of the problem details these tests assert on.</summary>
    private sealed record ProblemCode(string? Code);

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
}
