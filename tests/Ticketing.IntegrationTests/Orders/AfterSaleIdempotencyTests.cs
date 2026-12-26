using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Ticketing.Api.Authentication;
using Ticketing.Application.Orders;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Idempotency;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Orders;

/// <summary>
/// <c>Idempotency-Key</c> on refunds, exchanges and voids (spec sections 4 and 11).
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AfterSaleIdempotencyTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    // Keys are scoped to the caller, so every request in a test has to come from the same one.
    private readonly string _subject = Guid.CreateVersion7().ToString();

    private CheckoutHelper.SellableProduct _product = null!;

    public AfterSaleIdempotencyTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        FakePaymentGateway.Reset();

        _product = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task AfterSaleActions_WithoutAKey_Return400AndChangeNothing()
    {
        using var client = CreateClient();
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        (string Path, object Body)[] actions =
        [
            ($"/api/v1/orders/{orderId}/refunds", new RefundRequest(ticketIds, "no key")),
            ($"/api/v1/orders/{orderId}/exchanges", new ExchangeRequest(
                ticketIds, _product.SlotId, _product.TicketTypeId, "no key")),
            ($"/api/v1/tickets/{ticketIds[0]}/void", new VoidTicketRequest(
                VoidReasonCode.IssuedInError, "no key")),
        ];

        foreach (var (path, body) in actions)
        {
            using var response = await PostAsync(client, path, body, key: null);

            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, path);
            (await CodeOf(response)).ShouldBe("IDEMPOTENCY_KEY_REQUIRED", path);
        }

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Tickets.AsNoTracking().SingleAsync(Token)).Status.ShouldBe(TicketStatus.Issued);
    }

    [Fact]
    public async Task Refund_RetriedWithTheSameKey_ReplaysTheResponseAndRefundsOnce()
    {
        using var client = CreateClient();
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 2);

        var path = $"/api/v1/orders/{orderId}/refunds";
        var body = new RefundRequest([ticketIds[0]], "lost response");
        var key = Guid.CreateVersion7().ToString();

        using var first = await PostAsync(client, path, body, key);
        using var second = await PostAsync(client, path, body, key);

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        second.StatusCode.ShouldBe(HttpStatusCode.Created);
        second.Headers.Contains("Idempotency-Replayed").ShouldBeTrue();

        // Compared as text, because a client that parses the replay sees the text: enums in
        // particular have to come back as names (ADR 0006), not as their numbers.
        (await second.Content.ReadAsStringAsync(Token))
            .ShouldBe(await first.Content.ReadAsStringAsync(Token));

        await using var context = _fixture.CreateContext(Tenant());

        (await context.Refunds.CountAsync(r => r.OrderId == orderId, Token)).ShouldBe(1);
        (await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token))
            .RefundedAmount.ShouldBe(25.00m);
    }

    [Fact]
    public async Task Exchange_RetriedWithTheSameKey_ReplaysAndMovesTheTicketOnce()
    {
        using var client = CreateClient();
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        var path = $"/api/v1/orders/{orderId}/exchanges";
        var body = new ExchangeRequest(ticketIds, _product.SlotId, _product.TicketTypeId, "retry");
        var key = Guid.CreateVersion7().ToString();

        using var first = await PostAsync(client, path, body, key);
        using var second = await PostAsync(client, path, body, key);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.Headers.Contains("Idempotency-Replayed").ShouldBeTrue();

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Exchanges.CountAsync(e => e.OrderId == orderId, Token)).ShouldBe(1);
        (await context.Tickets.CountAsync(t => t.Status == TicketStatus.Issued, Token)).ShouldBe(1);
    }

    [Fact]
    public async Task Void_ReusingAKeyForAnotherTicket_IsRefusedRatherThanReplayed()
    {
        // Two voids with the same reason have identical bodies; only the path says which ticket.
        // Replaying the first answer would tell an agent the second ticket is void when it is not.
        using var client = CreateClient();
        var (_, ticketIds) = await BuyAsync(client, quantity: 2);

        var body = new VoidTicketRequest(VoidReasonCode.IssuedInError, "same words");
        var key = Guid.CreateVersion7().ToString();

        using var first = await PostAsync(
            client, $"/api/v1/tickets/{ticketIds[0]}/void", body, key);
        using var second = await PostAsync(
            client, $"/api/v1/tickets/{ticketIds[1]}/void", body, key);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await CodeOf(second)).ShouldBe(IdempotencyErrors.KeyReusedWithDifferentBody.Code);

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketIds[1], Token))
            .Status.ShouldBe(TicketStatus.Issued);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private HttpClient CreateClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId, roles: [Roles.Finance], subject: _subject));

        return client;
    }

    private async Task<(Guid OrderId, IReadOnlyList<Guid> TicketIds)> BuyAsync(
        HttpClient client,
        int quantity)
    {
        var cart = await CheckoutHelper.CreateCartAsync(client, Token);
        await CheckoutHelper.AddItemAsync(
            client, cart, _product.SlotId, _product.TicketTypeId, quantity, Token);
        var orderId = await CheckoutHelper.CheckoutAsync(client, cart, Token);

        await using var context = _fixture.CreateContext(Tenant());
        var providerRef = (await context.Payments.AsNoTracking()
            .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;

        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        using var anonymous = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        using var response = await anonymous.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var ticketIds = await context.Tickets.AsNoTracking()
            .Where(t => t.OrderId == orderId)
            .Select(t => t.Id)
            .ToListAsync(Token);

        return (orderId, ticketIds);
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client,
        string path,
        object body,
        string? key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, body.GetType()),
        };

        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return await client.SendAsync(request, Token);
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token))?.Code;

    private sealed record ProblemDocument(string? Code);
}
