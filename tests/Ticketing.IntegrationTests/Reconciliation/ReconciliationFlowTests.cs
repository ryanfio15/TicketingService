using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Channels;
using Ticketing.Application.Inventory;
using Ticketing.Application.Orders;
using Ticketing.Application.Reconciliation;
using Ticketing.Application.Reporting;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Reconciliation;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Reconciliation;

/// <summary>
/// The daily reconciliation's three checks, and the stuck-refund sweep
/// (docs/design/phase1.md section 12.7).
/// </summary>
/// <remarks>
/// Driven by resolving <see cref="ReconciliationService"/> and calling it, which is exactly what
/// the worker's pass does. The provider side comes from the in-memory gateway, whose
/// <c>HideFromSettlements</c> is what lets a test produce the finding that matters most: a
/// payment this database believes succeeded that the provider has no record of.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ReconciliationFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _slotId;
    private Guid _ticketTypeId;

    public ReconciliationFlowTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        FakePaymentGateway.Reset();
        await ClearFindingsAsync();

        var seeded = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token);

        _slotId = seeded.SlotId;
        _ticketTypeId = seeded.TicketTypeId;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Payments_WhenBothSidesAgree_RaisesNothing()
    {
        await BuyAsync(quantity: 2);

        var result = await ReconcilePaymentsAsync();

        result.Ran.ShouldBeTrue();

        // Asserted on this organization's findings rather than the pass's counters. The check is
        // cross-tenant by design — the worker runs it for everybody at once — and the fixture
        // database is shared, so the counters legitimately include other tests' rows. What this
        // test is about is that a payment both sides agree on produces nothing.
        (await OpenFindingsAsync()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Payments_AfterARefund_StillAgree(int refundedTickets)
    {
        var purchase = await BuyAsync(quantity: 2);
        using var support = CreateClient(Roles.Support);

        using var refunded = await PostAsync(
            support,
            $"/api/v1/orders/{purchase.OrderId}/refunds",
            new RefundRequest([.. purchase.TicketIds.Take(refundedTickets)], "buyer asked"));
        refunded.StatusCode.ShouldBe(HttpStatusCode.Created);

        await ReconcilePaymentsAsync();

        (await OpenFindingsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Payments_PaidAfterTheHoldsLapsed_AreReturnedAndStillAgree()
    {
        var purchase = await BuyAsync(quantity: 2, lapseHolds: true);

        purchase.TicketIds.ShouldBeEmpty();

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            (await context.Orders.AsNoTracking().SingleAsync(o => o.Id == purchase.OrderId, Token))
                .Status.ShouldBe(OrderStatus.RefundedUnavailable);
            (await context.Refunds.AsNoTracking().SingleAsync(r => r.OrderId == purchase.OrderId, Token))
                .Status.ShouldBe(RefundStatus.Succeeded);
        }

        await ReconcilePaymentsAsync();

        (await OpenFindingsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Payments_WhenTheProviderHasNoRecord_RaisesMissingAtProvider()
    {
        var purchase = await BuyAsync(quantity: 2);

        // The serious direction: this system confirmed an order and issued admissions against
        // money the provider does not report.
        FakePaymentGateway.HideFromSettlements(purchase.ProviderRef);

        var result = await ReconcilePaymentsAsync();

        result.Ran.ShouldBeTrue();

        var finding = (await OpenFindingsAsync()).ShouldHaveSingleItem();
        finding.Kind.ShouldBe(ReconciliationFindingKind.MissingAtProvider);
        finding.Reference.ShouldBe(purchase.ProviderRef);
        finding.ExpectedAmount.ShouldBe(50.00m);
    }

    [Fact]
    public async Task Payments_WhenTheProviderIsUnreachable_ChecksNothingAndFlagsNothing()
    {
        var purchase = await BuyAsync(quantity: 1);
        FakePaymentGateway.HideFromSettlements(purchase.ProviderRef);
        FakePaymentGateway.RefuseSettlementListing = true;

        var result = await ReconcilePaymentsAsync();

        // A false list is worse than no list: Finance stops trusting it. So an unreachable
        // provider means the check did not run, not that everything is missing.
        result.Ran.ShouldBeFalse();
        result.MissingAtProvider.ShouldBe(0);
        result.ExtraAtProvider.ShouldBe(0);
        result.AmountMismatches.ShouldBe(0);

        (await OpenFindingsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Payments_RunTwice_DoesNotDuplicateTheFinding()
    {
        var purchase = await BuyAsync(quantity: 1);
        FakePaymentGateway.HideFromSettlements(purchase.ProviderRef);

        await ReconcilePaymentsAsync();
        await ReconcilePaymentsAsync();

        // Re-detection updates the row rather than adding one, or the list Finance has to work
        // through grows by its own length every day.
        var finding = (await OpenFindingsAsync()).ShouldHaveSingleItem();
        finding.OccurrenceCount.ShouldBe(2);
    }

    [Fact]
    public async Task Payments_OnceTheDiscrepancyGoes_TheFindingIsClosed()
    {
        var purchase = await BuyAsync(quantity: 1);
        FakePaymentGateway.HideFromSettlements(purchase.ProviderRef);

        await ReconcilePaymentsAsync();
        (await OpenFindingsAsync()).ShouldHaveSingleItem();

        // The provider catches up. Reset would forget the intent entirely, which is a different
        // situation: the payment would stop existing rather than start being reported.
        FakePaymentGateway.RevealAllSettlements();

        await ReconcilePaymentsAsync();

        (await OpenFindingsAsync()).ShouldBeEmpty("a pass that found it clean closes it");

        // Closed by the pass, not a person: the two are different and the API shows which.
        var all = await AllFindingsAsync();
        all.ShouldHaveSingleItem().ResolvedBy.ShouldBeNull();
    }

    [Fact]
    public async Task Inventory_WhenTheCounterDisagreesWithTheTickets_RaisesDrift()
    {
        await BuyAsync(quantity: 2);

        // A ticket vanishing without the counter moving is exactly the bug this check exists to
        // catch: the two are written in one transaction, so they can only disagree if some path
        // bypassed one of them.
        await DeleteOneTicketAsync();
        await StartTheSlotAsync();

        var drifts = await ReconcileInventoryAsync();

        drifts.ShouldBe(1);

        var finding = (await OpenFindingsAsync()).ShouldHaveSingleItem();
        finding.Kind.ShouldBe(ReconciliationFindingKind.InventoryDrift);
        finding.ExpectedAmount.ShouldBe(2, "the pool still says two sold");
        finding.ActualAmount.ShouldBe(1, "only one admission exists");
    }

    [Fact]
    public async Task Inventory_WithAnAllotment_ReturnsEachUnitToItsOwnPool()
    {
        var channelId = await CreateChannelWithAllotmentAsync(units: 10);
        var viaChannel = await BuyAsync(quantity: 3, channelId);
        var shared = await BuyAsync(quantity: 3);

        using var support = CreateClient(Roles.Support);

        using (var refunded = await PostAsync(
            support,
            $"/api/v1/orders/{viaChannel.OrderId}/refunds",
            new RefundRequest([viaChannel.TicketIds[0]], "buyer asked")))
        {
            refunded.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        (await SoldAsync(channelId)).ShouldBe(2);
        (await SoldAsync(null)).ShouldBe(3, "a refund of the channel's ticket is not the shared pool's");

        using (var voided = await PostAsync(
            support,
            $"/api/v1/tickets/{shared.TicketIds[0]}/void",
            new VoidTicketRequest(VoidReasonCode.IssuedInError, null)))
        {
            voided.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await SoldAsync(channelId)).ShouldBe(2);
        (await SoldAsync(null)).ShouldBe(2);

        await _factory.CopyToReportingAsync(Token);

        using var finance = CreateClient(Roles.Finance);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var report = await finance.GetTicketingJsonAsync<ReportResponse<InventoryUtilizationRow>>(
            $"/api/v1/reports/inventory-utilization?from={today.AddDays(28):yyyy-MM-dd}&to={today.AddDays(32):yyyy-MM-dd}",
            Token);

        report!.Rows.Count.ShouldBe(2);
        report.Rows.ShouldAllBe(row => row.Sold == 2 && row.LiveTickets == 2);

        await StartTheSlotAsync();
        await ReconcileInventoryAsync();

        (await OpenFindingsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Inventory_AfterAnExchange_RaisesNothing()
    {
        // The unit went back on sale, so the ticket given up must not be counted against it.
        await BuyAsync(quantity: 2);
        await ExchangeOneTicketAsync();
        await StartTheSlotAsync();

        await ReconcileInventoryAsync();

        (await OpenFindingsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Inventory_WhileTheSlotIsStillSelling_IsNotCheckedAtAll()
    {
        await BuyAsync(quantity: 2);
        await DeleteOneTicketAsync();

        // The seeded slot is 30 days out. A pool that is still selling changes between the
        // counter read and the ticket count, and reporting that as drift would cry wolf on every
        // popular on-sale.
        //
        // Asserted on this organization's findings rather than the pass's count: the check is
        // cross-tenant, and an earlier test in this class leaves real, permanent drift behind on
        // its own slot by design.
        await ReconcileInventoryAsync();

        (await OpenFindingsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task StuckRefunds_AreRetriedAndCompleted()
    {
        var purchase = await BuyAsync(quantity: 1);

        // A refund committed but never sent: the exact state a crash between the commit and the
        // provider call leaves behind, and the gap M5 recorded as having nothing that retried it.
        var refundId = await StrandRefundAsync(purchase.OrderId, purchase.TicketIds[0]);

        await RetryStuckRefundsAsync();

        await using var context = _fixture.CreateContext(Tenant());
        var refund = await context.Refunds.AsNoTracking().SingleAsync(r => r.Id == refundId, Token);

        refund.Status.ShouldBe(RefundStatus.Succeeded);
        refund.SettledAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task StuckRefunds_TooRecentToBeStuck_AreLeftAlone()
    {
        var purchase = await BuyAsync(quantity: 1);
        var refundId = await StrandRefundAsync(
            purchase.OrderId, purchase.TicketIds[0], age: TimeSpan.Zero);

        // A refund committed moments ago is about to be sent by the request that created it.
        await RetryStuckRefundsAsync();

        await using var context = _fixture.CreateContext(Tenant());
        var refund = await context.Refunds.AsNoTracking().SingleAsync(r => r.Id == refundId, Token);

        refund.Status.ShouldBe(RefundStatus.Pending, "it is too recent to be considered stuck");
    }

    [Fact]
    public async Task StuckRefunds_TheProviderStillRefuses_BecomesAFindingForFinance()
    {
        var purchase = await BuyAsync(quantity: 1);
        await StrandRefundAsync(purchase.OrderId, purchase.TicketIds[0]);

        FakePaymentGateway.RefuseRefunds = true;

        await RetryStuckRefundsAsync();

        var finding = (await OpenFindingsAsync()).ShouldHaveSingleItem();
        finding.Kind.ShouldBe(ReconciliationFindingKind.RefundStuckPending);

        // The honest end state: money is owed and a person has to decide what to do.
        finding.Detail.ShouldContain("money has not moved");
    }

    [Fact]
    public async Task Findings_AreReadableAndResolvableThroughTheApi()
    {
        var purchase = await BuyAsync(quantity: 1);
        FakePaymentGateway.HideFromSettlements(purchase.ProviderRef);
        await ReconcilePaymentsAsync();

        await _factory.CopyToReportingAsync(Token);

        using var finance = CreateClient(Roles.Finance);

        var open = await finance.GetTicketingJsonAsync<List<ReconciliationFindingResponse>>(
            new Uri("/api/v1/reports/reconciliation", UriKind.Relative),
            Token);

        var finding = open!.ShouldHaveSingleItem();

        using var resolved = await finance.PostAsync(
            new Uri(
                $"/api/v1/reports/reconciliation/{finding.Id}/resolve",
                UriKind.Relative),
            content: null,
            Token);

        resolved.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await resolved.Content
            .ReadTicketingJsonAsync<ReconciliationFindingResponse>(Token);

        body!.ResolvedAt.ShouldNotBeNull();
        body.ResolvedBy.ShouldNotBeNullOrWhiteSpace("a decision needs an owner");

        // And it is audited, because closing a money discrepancy by hand is a sensitive action.
        await using var context = _fixture.CreateContext(Tenant());
        var audited = await context.AuditEntries.AsNoTracking()
            .CountAsync(
                a => a.EntityName == nameof(ReconciliationFinding) && a.Action == "Resolved",
                Token);

        audited.ShouldBe(1);
    }

    [Fact]
    public async Task Findings_AreReopenedWhenTheProblemIsStillThere()
    {
        var purchase = await BuyAsync(quantity: 1);
        FakePaymentGateway.HideFromSettlements(purchase.ProviderRef);
        await ReconcilePaymentsAsync();

        await _factory.CopyToReportingAsync(Token);

        using var finance = CreateClient(Roles.Finance);

        var open = await finance.GetTicketingJsonAsync<List<ReconciliationFindingResponse>>(
            new Uri("/api/v1/reports/reconciliation", UriKind.Relative),
            Token);

        using var resolve = await finance.PostAsync(
            new Uri(
                $"/api/v1/reports/reconciliation/{open!.Single().Id}/resolve",
                UriKind.Relative),
            content: null,
            Token);

        resolve.StatusCode.ShouldBe(HttpStatusCode.OK);

        // Somebody decided it was fine. It is not.
        await ReconcilePaymentsAsync();

        var reopened = (await OpenFindingsAsync()).ShouldHaveSingleItem();
        reopened.ResolvedAt.ShouldBeNull("the discrepancy is still there, so it is not resolved");
    }

    [Fact]
    public async Task Reconciliation_RequiresFinanceOrOrgAdmin()
    {
        using var manager = CreateClient(Roles.ProductManager);

        using var response = await manager.GetAsync(
            new Uri("/api/v1/reports/reconciliation", UriKind.Relative),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private HttpClient CreateClient(string role, Guid? channelId = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId, roles: [role], channelId: channelId));

        return client;
    }

    /// <summary>
    /// Empties the findings table before each test.
    /// </summary>
    /// <remarks>
    /// Every check is cross-tenant, as the worker runs it, and the fixture database is shared
    /// across the collection, so a finding left by an earlier test lands in this one's counts.
    /// The same reasoning the webhook tests record.
    /// </remarks>
    private async Task ClearFindingsAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        await context.Database.ExecuteSqlRawAsync("DELETE FROM ReconciliationFindings", Token);

        // The system never deletes one, so the copy does not follow.
        if (TicketingApiFactory.ReportingConnectionString is { } reporting)
        {
            await using var copy = DatabaseFixture.CreateContext(Tenant(), reporting);
            await copy.Database.ExecuteSqlRawAsync("DELETE FROM ReconciliationFindings", Token);
        }
    }

    private async Task<PaymentCheckResult> ReconcilePaymentsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider
            .GetRequiredService<ReconciliationService>()
            .ReconcilePaymentsAsync(
                DateTimeOffset.UtcNow.AddDays(-2),
                DateTimeOffset.UtcNow.AddDays(1),
                Token);
    }

    private async Task<int> ReconcileInventoryAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider
            .GetRequiredService<ReconciliationService>()
            .ReconcileInventoryAsync(Token);
    }

    private async Task<StuckRefundResult> RetryStuckRefundsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider
            .GetRequiredService<ReconciliationService>()
            .RetryStuckRefundsAsync(Token);
    }

    private async Task<IReadOnlyList<ReconciliationFinding>> OpenFindingsAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        return await context.ReconciliationFindings.AsNoTracking()
            .Where(f => f.OrganizationId == _organizationId && f.ResolvedAt == null)
            .ToListAsync(Token);
    }

    private async Task<IReadOnlyList<ReconciliationFinding>> AllFindingsAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        return await context.ReconciliationFindings.AsNoTracking()
            .Where(f => f.OrganizationId == _organizationId)
            .ToListAsync(Token);
    }

    private async Task<Guid> CreateChannelWithAllotmentAsync(int units)
    {
        using var admin = CreateClient(Roles.OrgAdmin);

        using var created = await admin.PostAsJsonAsync(
            "/api/v1/channels",
            new CreateChannelRequest("Allotted", "ALLOTTED", ChannelType.Web),
            Token);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var channel = (await created.Content.ReadTicketingJsonAsync<ChannelResponse>(Token))!;

        using var activated = await admin.PostAsync(
            new Uri($"/api/v1/channels/{channel.Id}/activate", UriKind.Relative), null, Token);
        activated.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var allotted = await admin.PutAsJsonAsync(
            $"/api/v1/slots/{_slotId}/allotments",
            new SetAllotmentRequest(channel.Id, units),
            Token);
        allotted.StatusCode.ShouldBe(HttpStatusCode.OK);

        return channel.Id;
    }

    private async Task<int> SoldAsync(Guid? channelId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        return (await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId && p.ChannelId == channelId, Token)).Sold;
    }

    private static async Task<HttpResponseMessage> PostAsync<T>(HttpClient client, string uri, T body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(body),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return await client.SendAsync(request, Token);
    }

    /// <summary>Moves one ticket to a new slot of the same product, at the same price.</summary>
    private async Task ExchangeOneTicketAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        var ticket = await context.Tickets.AsNoTracking().FirstAsync(t => t.SlotId == _slotId, Token);
        var from = await context.Slots.AsNoTracking().SingleAsync(s => s.Id == _slotId, Token);

        var startsAt = from.StartsAt.AddDays(1);

        var target = Slot.Create(
            _organizationId, from.ProductId, startsAt, startsAt.AddHours(2), null, startsAt).Value;

        context.Slots.Add(target);
        context.InventoryPools.Add(InventoryPool.Open(_organizationId, target.Id, 10).Value);
        await context.SaveChangesAsync(Token);

        using var support = CreateClient(Roles.Support);
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/api/v1/orders/{ticket.OrderId}/exchanges")
        {
            Content = JsonContent.Create(new ExchangeRequest(
                [ticket.Id], target.Id, ticket.TicketTypeId, "buyer asked to move")),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        using var response = await support.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>Removes one admission without touching the pool's counter.</summary>
    private async Task DeleteOneTicketAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        var ticket = await context.Tickets
            .Where(t => t.SlotId == _slotId)
            .FirstAsync(Token);

        context.Tickets.Remove(ticket);
        await context.SaveChangesAsync(Token);
    }

    /// <summary>Moves the slot into the past so the drift check will look at its pool.</summary>
    private async Task StartTheSlotAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        await context.Database.ExecuteSqlAsync(
            $"UPDATE Slots SET StartsAt = DATEADD(day, -1, SYSUTCDATETIME()) WHERE Id = {_slotId}",
            Token);
    }

    /// <summary>
    /// Leaves a refund committed but never sent, aged past the stuck threshold.
    /// </summary>
    /// <remarks>
    /// Written directly rather than through the endpoint, because the endpoint deliberately calls
    /// the provider straight after committing — the state being reproduced is the one where that
    /// call never happened. The row is aged by moving <c>CreatedAt</c> rather than the clock,
    /// since the sweep compares against the column.
    /// </remarks>
    private async Task<Guid> StrandRefundAsync(
        Guid orderId,
        Guid ticketId,
        TimeSpan? age = null)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var created = DateTimeOffset.UtcNow - (age ?? TimeSpan.FromHours(1));

        var refund = Refund.Record(
            _organizationId,
            orderId,
            "stranded by a crash",
            25.00m,
            0m,
            "USD",
            "finance@example.test",
            created).Value;

        refund.Include(ticketId);

        context.Refunds.Add(refund);
        await context.SaveChangesAsync(Token);

        return refund.Id;
    }

    private async Task<Purchase> BuyAsync(
        int quantity,
        Guid? channelId = null,
        bool lapseHolds = false)
    {
        using var buyer = CreateClient(Roles.BoxOffice, channelId);

        var cart = await CheckoutHelper.CreateCartAsync(buyer, Token);
        await CheckoutHelper.AddItemAsync(buyer, cart, _slotId, _ticketTypeId, quantity, Token);
        var orderId = await CheckoutHelper.CheckoutAsync(buyer, cart, Token);

        string providerRef;

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            providerRef = (await context.Payments.AsNoTracking()
                .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;

            if (lapseHolds)
            {
                await context.Holds.Where(h => h.SlotId == _slotId).ExecuteUpdateAsync(
                    set => set.SetProperty(h => h.Status, HoldStatus.Expired), Token);
            }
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

        var tickets = await buyer.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token);

        return new Purchase(orderId, providerRef, [.. tickets!.Select(t => t.Id)]);
    }

    private sealed record Purchase(
        Guid OrderId,
        string ProviderRef,
        IReadOnlyList<Guid> TicketIds);
}
