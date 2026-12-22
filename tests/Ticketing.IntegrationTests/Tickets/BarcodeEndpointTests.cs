using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Tickets;

/// <summary>The barcode endpoint and its two representations (spec section 10).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class BarcodeEndpointTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _slotId;
    private Guid _adultId;

    public BarcodeEndpointTests(DatabaseFixture fixture)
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
    public async Task Barcode_AsJson_ReturnsATokenThatVerifies()
    {
        using var client = CreateClient();
        var ticketId = await FirstTicketIdAsync(client);

        var barcode = await client.GetTicketingJsonAsync<BarcodeResponseDto>(
            $"/api/v1/tickets/{ticketId}/barcode", Token);

        barcode!.TicketId.ShouldBe(ticketId);
        barcode.Token.ShouldStartWith("T1.");

        // End to end: what the endpoint hands out is what a gate can verify.
        await using var scope = _factory.Services.CreateAsyncScope();
        var signer = scope.ServiceProvider.GetRequiredService<ITicketSigner>();

        var verified = await signer.VerifyAsync(barcode.Token, Token);

        verified.IsSuccess.ShouldBeTrue();
        verified.Value.TicketId.ShouldBe(ticketId);
    }

    [Fact]
    public async Task Barcode_AsPng_ReturnsAnImage()
    {
        using var client = CreateClient();
        var ticketId = await FirstTicketIdAsync(client);

        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/tickets/{ticketId}/barcode");

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/png"));

        using var response = await client.SendAsync(request, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");

        var bytes = await response.Content.ReadAsByteArrayAsync(Token);

        // The PNG signature, so this is an image rather than a JSON body with the wrong header.
        bytes.Length.ShouldBeGreaterThan(100);
        bytes[..8].ShouldBe([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
    }

    [Fact]
    public async Task Barcode_ForAnotherOrganizationsTicket_Returns404()
    {
        using var client = CreateClient();
        var ticketId = await FirstTicketIdAsync(client);

        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(), roles: [Roles.BoxOffice]));

        using var response = await stranger.GetAsync(
            new Uri($"/api/v1/tickets/{ticketId}/barcode", UriKind.Relative), Token);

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

    private async Task<Guid> FirstTicketIdAsync(HttpClient client)
    {
        var cart = await CheckoutHelper.CreateCartAsync(client, Token);
        await CheckoutHelper.AddItemAsync(client, cart, _slotId, _adultId, 1, Token);
        var orderId = await CheckoutHelper.CheckoutAsync(client, cart, Token);

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var payment = context.Payments.Single(p => p.OrderId == orderId);
            FakePaymentGateway.Settle(payment.ProviderRef);

            var body = FakePaymentGateway.WebhookBodyFor(
                payment.ProviderRef, "evt_" + Guid.CreateVersion7().ToString("N"));

            using var anonymous = _factory.CreateClient();
            using var webhook = new HttpRequestMessage(
                HttpMethod.Post, "/api/v1/webhooks/payments/fake")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };

            webhook.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

            using var response = await anonymous.SendAsync(webhook, Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var tickets = await client.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token);

        return tickets!.Single().Id;
    }

    private sealed record BarcodeResponseDto(Guid TicketId, string Token);
}
