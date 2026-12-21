using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Ticketing.Api.Authentication;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Tickets;

/// <summary>
/// Issuance on the confirmation paths (docs/design/phase1.md sections 9 and 10).
/// </summary>
/// <remarks>
/// Spec section 9 step 6 puts issuance inside the confirming transaction, so these drive it the
/// way production does — over HTTP, with the webhook posted <em>unauthenticated</em> as a
/// provider sends it (ADR 0007), rather than by calling the issuer directly.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class TicketIssuanceTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _slotId;
    private Guid _adultId;

    public TicketIssuanceTests(DatabaseFixture fixture)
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
    public async Task Confirmation_IssuesOneTicketPerUnit()
    {
        // A line of three adults is three tickets, each with its own code, because spec section
        // 10 makes every unit independently redeemable, voidable and refundable.
        using var client = CreateClient();

        var orderId = await BuyAsync(client, quantity: 3);

        var tickets = await ReadTicketsAsync(client, orderId);

        tickets.Count.ShouldBe(3);
        tickets.Select(t => t.Code).Distinct(StringComparer.Ordinal).Count().ShouldBe(3);
        tickets.ShouldAllBe(t => t.Status == TicketStatus.Issued);
        tickets.ShouldAllBe(t => t.Version == 1);
        tickets.ShouldAllBe(t => t.RedemptionCount == 0);
        tickets.ShouldAllBe(t => t.MaxRedemptions == 1);
        tickets.ShouldAllBe(t => t.SlotId == _slotId);
    }

    [Fact]
    public async Task Confirmation_SetsTheEntryWindowFromTheSlot()
    {
        // Spec section 10: the window is the slot plus an entry allowance before it starts.
        using var client = CreateClient();

        var orderId = await BuyAsync(client, quantity: 1);

        var ticket = (await ReadTicketsAsync(client, orderId)).Single();

        await using var context = _fixture.CreateContext(Tenant());
        var slot = await context.Slots.AsNoTracking().SingleAsync(s => s.Id == _slotId, Token);

        ticket.ValidFrom.ShouldBe(
            slot.StartsAt.AddMinutes(-TicketIssuer.DefaultEntryWindowMinutes));

        ticket.ValidTo.ShouldBe(slot.EndsAt);
    }

    [Fact]
    public async Task ARedeliveredWebhook_DoesNotIssueTwice()
    {
        // At-least-once delivery is the provider's contract, and the inbox is not the only guard:
        // the reconciler can confirm the same order from a different direction. Issuance has to
        // be idempotent in its own right, or a buyer ends up with twice the admissions they paid
        // for -- each one scannable.
        using var client = CreateClient();

        var orderId = await BuyAsync(client, quantity: 2);

        var providerRef = await ProviderRefOf(orderId);
        var body = FakePaymentGateway.WebhookBodyFor(providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        using var redelivered = await PostWebhookAsync(body);
        redelivered.StatusCode.ShouldBe(HttpStatusCode.OK);

        var tickets = await ReadTicketsAsync(client, orderId);

        tickets.Count.ShouldBe(2, "a second confirmation must not double the admissions");
    }

    [Fact]
    public async Task AnUnpaidOrder_HasNoTicketsButIsNotAFourOhFour()
    {
        // A client polling straight after checkout should see "not yet", not "no such order".
        using var client = CreateClient();

        var cart = await CheckoutHelper.CreateCartAsync(client, Token);
        await CheckoutHelper.AddItemAsync(client, cart, _slotId, _adultId, 1, Token);
        var checkout = await CheckoutHelper.CheckoutAsync(client, cart, Token);

        var tickets = await ReadTicketsAsync(client, checkout);

        tickets.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnotherOrganizationsTickets_AreNotReadable()
    {
        // The code is a bearer credential, so leaking one across tenants is worse than leaking
        // most reads: whoever has it can be admitted.
        using var client = CreateClient();
        var orderId = await BuyAsync(client, quantity: 1);

        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(), roles: [Roles.BoxOffice]));

        using var response = await stranger.GetAsync(
            new Uri($"/api/v1/orders/{orderId}/tickets", UriKind.Relative), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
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

    private async Task<Guid> BuyAsync(HttpClient client, int quantity)
    {
        var cart = await CheckoutHelper.CreateCartAsync(client, Token);
        await CheckoutHelper.AddItemAsync(client, cart, _slotId, _adultId, quantity, Token);
        var orderId = await CheckoutHelper.CheckoutAsync(client, cart, Token);

        var providerRef = await ProviderRefOf(orderId);
        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        using var response = await PostWebhookAsync(body);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return orderId;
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

    private static async Task<IReadOnlyList<TicketResponse>> ReadTicketsAsync(
        HttpClient client,
        Guid orderId)
    {
        var tickets = await client.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token);

        return tickets!;
    }

    private async Task<string> ProviderRefOf(Guid orderId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        return (await context.Payments.AsNoTracking()
            .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
    }

    private async Task SeedAsync()
    {
        var seeded = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token);

        _slotId = seeded.SlotId;
        _adultId = seeded.TicketTypeId;
    }
}
