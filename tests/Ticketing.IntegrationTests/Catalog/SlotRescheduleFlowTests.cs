using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Ticketing.Api.Authentication;
using Ticketing.Api.Controllers;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Webhooks;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Catalog;

/// <summary>Moving a slot that has already sold tickets (docs/design/phase1.md section 12.4).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SlotRescheduleFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _venueId;
    private Guid _slotId;
    private Guid _adultId;

    public SlotRescheduleFlowTests(DatabaseFixture fixture)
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

        _venueId = seeded.VenueId;
        _slotId = seeded.SlotId;
        _adultId = seeded.TicketTypeId;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Reschedule_AfterTicketsAreSold_TheOriginalQrIsAdmittedAtTheNewTime()
    {
        using var staff = CreateClient(Roles.OrgAdmin);
        var ticketId = await BuyOneAsync(staff);

        // The QR the buyer already has, signed with the old entry window inside it.
        var barcode = await staff.GetTicketingJsonAsync<BarcodeResponse>(
            $"/api/v1/tickets/{ticketId}/barcode", Token);

        using var gate = CreateClient(Roles.GateStaff, _venueId);
        (await ScanAsync(gate, barcode!.Token)).ShouldBe(
            RedemptionResult.NotYetValid, "the slot is still a month away");

        var startsAt = DateTimeOffset.UtcNow.AddMinutes(10);
        await RescheduleAsync(staff, startsAt, startsAt.AddHours(3), startsAt);

        (await ScanAsync(gate, barcode.Token)).ShouldBe(RedemptionResult.Accepted);
    }

    [Fact]
    public async Task Reschedule_UpdatesTheManifestAndTellsTheSellers()
    {
        using var staff = CreateClient(Roles.OrgAdmin);
        var ticketId = await BuyOneAsync(staff);

        using var gate = CreateClient(Roles.GateStaff, _venueId);
        var before = await gate.GetTicketingJsonAsync<SlotManifest>(
            $"/api/v1/slots/{_slotId}/manifest", Token);

        var startsAt = DateTimeOffset.UtcNow.AddDays(60);
        await RescheduleAsync(staff, startsAt, startsAt.AddHours(2), startsAt);

        var delta = await gate.GetTicketingJsonAsync<SlotManifest>(
            $"/api/v1/slots/{_slotId}/manifest?since={Uri.EscapeDataString(before!.AsOf.ToString("O"))}",
            Token);

        var moved = delta!.Tickets.ShouldHaveSingleItem();
        moved.TicketId.ShouldBe(ticketId);
        moved.ValidFrom.ShouldBe(startsAt.AddMinutes(-TicketIssuer.DefaultEntryWindowMinutes));
        moved.ValidTo.ShouldBe(startsAt.AddHours(2));

        await using var context = _fixture.CreateContext(Tenant());
        var message = await context.OutboxMessages.AsNoTracking()
            .SingleAsync(m => m.Type == WebhookEventTypes.SlotChanged, Token);

        message.SlotId.ShouldBe(_slotId, "every partner that sold the slot needs to hear");
        message.Payload.ShouldContain(_slotId.ToString());
    }

    [Fact]
    public async Task Reschedule_OfOnlyTheSalesWindow_LeavesTicketsAloneAndTellsNobody()
    {
        using var staff = CreateClient(Roles.OrgAdmin);
        var ticketId = await BuyOneAsync(staff);

        await using var context = _fixture.CreateContext(Tenant());
        var before = await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketId, Token);
        var slot = await context.Slots.AsNoTracking().SingleAsync(s => s.Id == _slotId, Token);

        await RescheduleAsync(staff, slot.StartsAt, slot.EndsAt, slot.StartsAt.AddHours(-1));

        var after = await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketId, Token);
        after.UpdatedAt.ShouldBe(before.UpdatedAt);

        (await context.OutboxMessages.AsNoTracking()
            .AnyAsync(m => m.Type == WebhookEventTypes.SlotChanged, Token)).ShouldBeFalse();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private HttpClient CreateClient(string role, Guid? venueId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId, roles: [role], venueId: venueId));

        return client;
    }

    private async Task RescheduleAsync(
        HttpClient staff,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        DateTimeOffset salesCloseAt)
    {
        var slot = await staff.GetTicketingJsonAsync<SlotResponse>($"/api/v1/slots/{_slotId}", Token);

        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/slots/{_slotId}")
        {
            Content = JsonContent.Create(
                new UpdateSlotRequest(startsAt, endsAt, null, salesCloseAt)),
        };

        request.Headers.TryAddWithoutValidation("If-Match", slot!.ETag);

        using var response = await staff.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task<RedemptionResult> ScanAsync(HttpClient gate, string token)
    {
        using var response = await gate.PostAsJsonAsync(
            "/api/v1/redemptions",
            new RedeemRequest(token, null, null, "scanner-1", "North"),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content.ReadTicketingJsonAsync<RedemptionOutcome>(Token))!.Result;
    }

    private async Task<Guid> BuyOneAsync(HttpClient buyer)
    {
        var cart = await CheckoutHelper.CreateCartAsync(buyer, Token);
        await CheckoutHelper.AddItemAsync(buyer, cart, _slotId, _adultId, 1, Token);
        var orderId = await CheckoutHelper.CheckoutAsync(buyer, cart, Token);

        await using var context = _fixture.CreateContext(Tenant());
        var providerRef = (await context.Payments.AsNoTracking()
            .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;

        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        // Anonymous, as a real provider is (ADR 0007).
        using var provider = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        using var response = await provider.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var tickets = await buyer.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token);

        return tickets!.ShouldHaveSingleItem().Id;
    }
}
