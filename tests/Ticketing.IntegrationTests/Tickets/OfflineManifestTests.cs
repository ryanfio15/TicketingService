using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Venues;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Tickets;

/// <summary>
/// The offline manifest and batch upload (docs/design/phase1.md section 10).
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class OfflineManifestTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _venueId;
    private Guid _slotId;
    private Guid _ticketTypeId;

    public OfflineManifestTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        // Deliberately no TenantOverride. The manifest and batch upload read the venue from the
        // device's own token, and substituting the tenant context would mean the claim never
        // reached them -- the test would pass on plumbing no deployment uses (ADR 0007).
        _factory = new TicketingApiFactory();

        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync() => await SeedAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Manifest_CarriesTicketStatesAndVerificationKeys()
    {
        var tickets = await IssueAsync(count: 2);
        await EnsureSigningKeyAsync();

        using var gate = CreateGateClient(_venueId);

        var manifest = await gate.GetTicketingJsonAsync<SlotManifest>(
            $"/api/v1/slots/{_slotId}/manifest", Token);

        manifest!.SlotId.ShouldBe(_slotId);
        manifest.Tickets.Count.ShouldBe(2);
        manifest.Tickets.Select(t => t.TicketId).ShouldBe(tickets, ignoreOrder: true);
        manifest.Tickets.ShouldAllBe(t => t.Status == TicketStatus.Issued);

        manifest.PublicKeys.ShouldNotBeEmpty(
            "a scanner with no network verifies signatures from these alone");

        manifest.PublicKeys.ShouldAllBe(k => !string.IsNullOrWhiteSpace(k.PublicKey));
    }

    [Fact]
    public async Task Manifest_WithSince_ReturnsOnlyWhatChanged()
    {
        var tickets = await IssueAsync(count: 2);
        using var gate = CreateGateClient(_venueId);

        var first = await gate.GetTicketingJsonAsync<SlotManifest>(
            $"/api/v1/slots/{_slotId}/manifest", Token);

        // Change exactly one ticket, then ask for the delta from the first response's watermark.
        await VoidDirectlyAsync(tickets[0]);

        var delta = await gate.GetTicketingJsonAsync<SlotManifest>(
            $"/api/v1/slots/{_slotId}/manifest?since={Uri.EscapeDataString(first!.AsOf.ToString("O"))}",
            Token);

        delta!.Tickets.Count.ShouldBe(1, "only the changed ticket needs sending again");
        delta.Tickets[0].TicketId.ShouldBe(tickets[0]);
        delta.Tickets[0].Status.ShouldBe(TicketStatus.Voided);
    }

    [Fact]
    public async Task Manifest_ForAnotherVenuesSlot_Returns404()
    {
        await IssueAsync(count: 1);

        using var elsewhere = CreateGateClient(Guid.CreateVersion7());

        using var response = await elsewhere.GetAsync(
            new Uri($"/api/v1/slots/{_slotId}/manifest", UriKind.Relative), Token);

        response.StatusCode.ShouldBe(
            HttpStatusCode.NotFound,
            "a device must not learn another building's admissions by asking");
    }

    [Fact]
    public async Task Batch_AppliesEarliestScanFirstAndFlagsTheDuplicate()
    {
        // Spec section 10: "If two offline gates admitted the same ticket, the earliest scan wins
        // and the duplicate is flagged in the redemption report." Uploaded latest-first on
        // purpose, so passing proves the ordering is by scan time rather than upload order.
        var tickets = await IssueAsync(count: 1);
        var ticket = await ReadTicketAsync(tickets[0]);

        var early = ticket.ValidFrom.AddMinutes(5);
        var late = ticket.ValidFrom.AddMinutes(30);

        using var gate = CreateGateClient(_venueId);

        var response = await UploadAsync(gate, new RedeemBatchRequest(
            "scanner-1",
            [
                new OfflineScan(null, ticket.Code, ticket.Version, late, "South"),
                new OfflineScan(null, ticket.Code, ticket.Version, early, "North"),
            ]));

        response.Accepted.ShouldBe(1);
        response.Duplicates.ShouldBe(1);

        // Outcomes come back in upload order, so index 1 is the early scan that should have won.
        response.Outcomes[1].Result.ShouldBe(RedemptionResult.Accepted);
        response.Outcomes[0].Result.ShouldBe(RedemptionResult.AlreadyRedeemed);
        response.Outcomes[0].Duplicate.ShouldBeTrue();

        await using var context = _fixture.CreateContext(Tenant());

        var accepted = await context.Redemptions.AsNoTracking()
            .SingleAsync(r => r.TicketId == tickets[0] && r.Result == RedemptionResult.Accepted, Token);

        accepted.Gate.ShouldBe("North", "the earliest gate is the one that admitted them");
        accepted.ScannedAt.ShouldBe(early, "recorded at the device's time, not the upload's");

        var duplicate = await context.Redemptions.AsNoTracking()
            .SingleAsync(r => r.TicketId == tickets[0] && r.Result == RedemptionResult.AlreadyRedeemed, Token);

        duplicate.Gate.ShouldBe("South", "both gates appear in the report");
    }

    [Fact]
    public async Task Batch_WithRubbish_RecordsEachOutcomeWithoutFailingTheUpload()
    {
        // A device offline for hours will have read car park passes and supermarket codes. One
        // unreadable scan must not reject the batch its real admissions are in.
        var tickets = await IssueAsync(count: 1);
        var ticket = await ReadTicketAsync(tickets[0]);

        using var gate = CreateGateClient(_venueId);

        var response = await UploadAsync(gate, new RedeemBatchRequest(
            "scanner-2",
            [
                new OfflineScan("T1.nope.nope.nope", null, null, ticket.ValidFrom.AddMinutes(2), "North"),
                new OfflineScan(null, ticket.Code, ticket.Version, ticket.ValidFrom.AddMinutes(3), "North"),
                new OfflineScan(null, "AAAAAAAAAAAAAAAAAAAAAAAAAA", 1, ticket.ValidFrom.AddMinutes(4), "North"),
            ]));

        response.Accepted.ShouldBe(1);
        response.Outcomes[0].Result.ShouldBe(RedemptionResult.InvalidSignature);
        response.Outcomes[1].Result.ShouldBe(RedemptionResult.Accepted);
        response.Outcomes[2].Result.ShouldBe(RedemptionResult.NotFound);

        await using var context = _fixture.CreateContext(Tenant());
        var recorded = await context.Redemptions.AsNoTracking()
            .CountAsync(r => r.DeviceId == "scanner-2", Token);

        recorded.ShouldBe(3, "every scan belongs in the gate report, readable or not");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private HttpClient CreateGateClient(Guid venueId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId,
                roles: [Roles.GateStaff],
                venueId: venueId));

        return client;
    }

    private static async Task<RedeemBatchResponse> UploadAsync(
        HttpClient client,
        RedeemBatchRequest request)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/redemptions/batch")
        {
            Content = JsonContent.Create(request),
        };

        using var response = await client.SendAsync(message, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content.ReadTicketingJsonAsync<RedeemBatchResponse>(Token))!;
    }

    private async Task<Ticket> ReadTicketAsync(Guid ticketId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        return await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketId, Token);
    }

    private async Task VoidDirectlyAsync(Guid ticketId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var ticket = await context.Tickets.SingleAsync(t => t.Id == ticketId, Token);
        ticket.Void("issued in error", DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();

        await context.SaveChangesAsync(Token);
    }

    private async Task EnsureSigningKeyAsync()
    {
        // Keys are created on first signature, so the manifest has none until something signs.
        await using var scope = _factory.Services.CreateAsyncScope();
        var signer = scope.ServiceProvider.GetRequiredService<ITicketSigner>();

        await signer.SignAsync(
            _organizationId,
            new BarcodePayload(
                Guid.CreateVersion7(),
                _slotId,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddHours(1),
                1),
            Token);
    }

    private async Task<IReadOnlyList<Guid>> IssueAsync(int count)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var now = DateTimeOffset.UtcNow;
        var ids = new List<Guid>(count);

        for (var i = 0; i < count; i++)
        {
            var ticket = Ticket.Issue(
                _organizationId,
                Guid.CreateVersion7(),
                Guid.CreateVersion7(),
                _slotId,
                _ticketTypeId,
                now.AddHours(-1),
                now.AddHours(4),
                now).Value;

            context.Tickets.Add(ticket);
            ids.Add(ticket.Id);
        }

        await context.SaveChangesAsync(Token);

        return ids;
    }

    private async Task SeedAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        var venue = Venue.Create(_organizationId, "Manifest Venue", "America/New_York", 500).Value;
        venue.SetTaxJurisdiction("US-NY");

        var product = Product.Create(
            _organizationId, venue.Id, "Manifest Product", ProductKind.Event, null, 100).Value;

        var start = DateTimeOffset.UtcNow.AddHours(1);
        var slot = Slot.Create(
            _organizationId, product.Id, start, start.AddHours(3), null, start).Value;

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

        _venueId = venue.Id;
        _slotId = slot.Id;
        _ticketTypeId = adult.Id;
    }
}
