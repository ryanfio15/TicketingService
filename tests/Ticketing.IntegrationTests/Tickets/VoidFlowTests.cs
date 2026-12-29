using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Tickets;

/// <summary>Voiding tickets (docs/design/phase1.md section 11).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class VoidFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _slotId;
    private Guid _adultId;

    public VoidFlowTests(DatabaseFixture fixture)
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
    public async Task Void_InvalidatesTheTicketAndReturnsItsUnit()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 2);

        var voided = await VoidAsync(client, ticketIds[0], VoidReasonCode.IssuedInError);

        voided.Status.ShouldBe(TicketStatus.Voided);

        await using var context = _fixture.CreateContext(Tenant());

        var pool = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId, Token);

        pool.Sold.ShouldBe(1, "the withdrawn admission's seat goes back on sale");

        var order = await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);
        order.RefundedAmount.ShouldBe(0m, "a void moves no money");

        var events = await context.OutboxMessages
            .CountAsync(m => m.Type == "ticket.voided", Token);

        events.ShouldBe(1);
    }

    [Fact]
    public async Task Void_WithoutAReasonCode_IsRefused()
    {
        using var client = CreateClient(Roles.Support);
        var (_, ticketIds) = await BuyAsync(client, quantity: 1);

        using var response = await PostVoidAsync(client, ticketIds[0], reasonCode: null);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        await using var context = _fixture.CreateContext(Tenant());
        var ticket = await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.Id == ticketIds[0], Token);

        ticket.Status.ShouldBe(TicketStatus.Issued);
    }

    [Fact]
    public async Task Void_Twice_IsIdempotentAndReturnsTheUnitOnce()
    {
        // The second call must not credit the pool again -- that would invent a seat.
        using var client = CreateClient(Roles.Support);
        // Two, because a pool with nothing sold refuses to give back more anyway.
        var (_, ticketIds) = await BuyAsync(client, quantity: 2);

        await VoidAsync(client, ticketIds[0], VoidReasonCode.Fraud);

        using var second = await PostVoidAsync(client, ticketIds[0], VoidReasonCode.Fraud);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);

        await using var context = _fixture.CreateContext(Tenant());
        var pool = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId, Token);

        pool.Sold.ShouldBe(1, "two tickets bought, one voided, one unit back");
    }

    [Fact]
    public async Task Void_OfARedeemedTicket_IsRefused()
    {
        using var client = CreateClient(Roles.Support);
        var (_, ticketIds) = await BuyAsync(client, quantity: 1);

        await RedeemAsync(ticketIds[0]);

        using var response = await PostVoidAsync(
            client, ticketIds[0], VoidReasonCode.ComplimentaryWithdrawn);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(TicketErrors.AlreadyRedeemed.Code);
    }

    [Fact]
    public async Task Void_ByACallerWithoutAfterSaleRights_IsForbidden()
    {
        using var client = CreateClient(Roles.Support);
        var (_, ticketIds) = await BuyAsync(client, quantity: 1);

        using var gate = _factory.CreateClient();
        gate.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId, roles: [Roles.GateStaff]));

        using var response = await PostVoidAsync(gate, ticketIds[0], VoidReasonCode.Fraud);

        response.StatusCode.ShouldBe(
            HttpStatusCode.Forbidden,
            "scanning tickets is not authority to withdraw them");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private HttpClient CreateClient(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(organizationId: _organizationId, roles: [role]));

        return client;
    }

    private async Task RedeemAsync(Guid ticketId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var ticket = await context.Tickets.SingleAsync(t => t.Id == ticketId, Token);
        var venueId = await context.Slots
            .Where(s => s.Id == ticket.SlotId)
            .Join(context.Products, s => s.ProductId, p => p.Id, (_, p) => p.VenueId)
            .SingleAsync(Token);

        await using var scope = _factory.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITicketRedemptionRepository>();

        var admitted = await repository.TryRedeemAsync(
            ticket.Code, ticket.Version, venueId, ticket.ValidFrom.AddMinutes(1), Token);

        admitted.ShouldNotBeNull();
    }

    private async Task<(Guid OrderId, IReadOnlyList<Guid> TicketIds)> BuyAsync(
        HttpClient client,
        int quantity)
    {
        var cart = await CheckoutHelper.CreateCartAsync(client, Token);
        await CheckoutHelper.AddItemAsync(client, cart, _slotId, _adultId, quantity, Token);
        var orderId = await CheckoutHelper.CheckoutAsync(client, cart, Token);

        string providerRef;

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            providerRef = (await context.Payments.AsNoTracking()
                .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
        }

        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        using (var anonymous = _factory.CreateClient())
        using (var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        })
        {
            request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

            using var response = await anonymous.SendAsync(request, Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var tickets = await client.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token);

        return (orderId, [.. tickets!.Select(t => t.Id)]);
    }

    private static async Task<TicketResponse> VoidAsync(
        HttpClient client,
        Guid ticketId,
        VoidReasonCode reasonCode)
    {
        using var response = await PostVoidAsync(client, ticketId, reasonCode);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content.ReadTicketingJsonAsync<TicketResponse>(Token))!;
    }

    private static Task<HttpResponseMessage> PostVoidAsync(
        HttpClient client,
        Guid ticketId,
        VoidReasonCode? reasonCode)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/tickets/{ticketId}/void")
        {
            Content = JsonContent.Create(new VoidTicketRequest(reasonCode, "integration test")),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return client.SendAsync(request, Token);
    }

    private sealed record ProblemDocument(string? Code, int? Status);
}
