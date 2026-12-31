using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Ticketing.Api.Authentication;
using Ticketing.Application.Common;
using Ticketing.Application.Orders;
using Ticketing.Application.Pricing;
using Ticketing.Application.Reporting;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Pricing;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Reporting;

/// <summary>
/// Reports and the rollups behind them (docs/design/phase1.md section 12.7).
/// </summary>
/// <remarks>
/// A real purchase is driven over HTTP and then the rollup pass is called the way the worker
/// calls it, so the figures come from the same path production uses rather than from rows a test
/// inserted. The point of the whole slice is that a report agrees with what was actually sold, and
/// a test that seeds its own rollups could not detect the day the recompute stopped agreeing.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ReportingFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _productId;
    private Guid _slotId;
    private Guid _ticketTypeId;
    private Guid _venueId;

    public ReportingFlowTests(DatabaseFixture fixture)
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

        _productId = seeded.ProductId;
        _slotId = seeded.SlotId;
        _ticketTypeId = seeded.TicketTypeId;
        _venueId = seeded.VenueId;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Sales_ReportsWhatWasActuallySold()
    {
        await BuyAsync(quantity: 3);
        await RebuildAsync();

        var report = await SalesAsync(SalesGrouping.Day);

        var row = report.Rows.ShouldHaveSingleItem();
        row.Units.ShouldBe(3);
        row.Net.ShouldBe(75.00m, "three admissions at the seeded 25.00");
        row.Currency.ShouldBe("USD");

        // A sales figure is as fresh as the last rollup pass, not the last order, so the response
        // has to say when that was.
        report.ComputedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task Sales_SplitsWhatWasChargedIntoDiscountsFeesAndTax()
    {
        _factory.ConfigurationOverrides["Tax:Rates:US-NY"] = "10";
        await AddPriceRuleAsync("Midweek", PricingStage.Date, -20m);
        await AddPriceRuleAsync("Booking fee", PricingStage.Fees, 10m);

        // Each: 25.00 - 5.00 + 2.00 = 22.00, and 2.20 tax.
        await BuyAsync(quantity: 2);
        await RebuildAsync();

        var row = (await SalesAsync(SalesGrouping.Day)).Rows.ShouldHaveSingleItem();

        row.Gross.ShouldBe(50.00m);
        row.Discounts.ShouldBe(10.00m);
        row.Fees.ShouldBe(4.00m);
        row.Tax.ShouldBe(4.40m);
        row.Net.ShouldBe(48.40m);
    }

    [Fact]
    public async Task Sales_AtVenuesInDifferentZones_UseEachVenuesOwnDay()
    {
        var island = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token);

        await BuyAsync(quantity: 1);
        await BuyAsync(quantity: 2, island.SlotId, island.TicketTypeId);

        // Noon UTC is that morning in New York and already the next day in Kiritimati (UTC+14).
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
        var noon = new DateTimeOffset(day, new TimeOnly(12, 0), TimeSpan.Zero);

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE Venues SET TimeZoneId = 'Pacific/Kiritimati' WHERE Id = {island.VenueId}",
                Token);
            await context.Database.ExecuteSqlAsync(
                $"UPDATE Orders SET ConfirmedAt = {noon} WHERE OrganizationId = {_organizationId}",
                Token);
        }

        await RebuildAsync();

        (await SalesAsync(SalesGrouping.Slot, day, day))
            .Rows.ShouldHaveSingleItem().SlotId.ShouldBe(_slotId);
        (await SalesAsync(SalesGrouping.Slot, day.AddDays(1), day.AddDays(1)))
            .Rows.ShouldHaveSingleItem().SlotId.ShouldBe(island.SlotId);
    }

    [Fact]
    public async Task Reports_FilteredByVenue_ShowOnlyThatVenue()
    {
        var other = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token);

        var here = await BuyAsync(quantity: 1);
        var there = await BuyAsync(quantity: 2, other.SlotId, other.TicketTypeId);

        using var finance = CreateClient(Roles.Finance);
        await RefundAsync(finance, here.OrderId, here.TicketIds);
        await RefundAsync(finance, there.OrderId, there.TicketIds);
        await RebuildAsync();

        var filter = $"&venueId={other.VenueId}";

        (await finance.GetTicketingJsonAsync<ReportResponse<SalesReportRow>>(
            SoldRangeUri("sales") + filter, Token))!
            .Rows.ShouldHaveSingleItem().Units.ShouldBe(2);

        (await finance.GetTicketingJsonAsync<ReportResponse<RefundReportRow>>(
            SoldRangeUri("refunds") + filter, Token))!
            .Rows.ShouldHaveSingleItem().OrderId.ShouldBe(there.OrderId);

        (await finance.GetTicketingJsonAsync<ReportResponse<RedemptionReportRow>>(
            SlotRangeUri("redemptions") + filter, Token))!
            .Rows.ShouldHaveSingleItem().SlotId.ShouldBe(other.SlotId);

        (await finance.GetTicketingJsonAsync<ReportResponse<InventoryUtilizationRow>>(
            SlotRangeUri("inventory-utilization") + filter, Token))!
            .Rows.ShouldHaveSingleItem().SlotId.ShouldBe(other.SlotId);

        // Without the filter, both.
        (await finance.GetTicketingJsonAsync<ReportResponse<RefundReportRow>>(
            SoldRangeUri("refunds"), Token))!.Rows.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Reports_ForAVenueOfAnotherOrganization_Are404()
    {
        var stranger = Guid.CreateVersion7();
        var theirs = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, new TestTenantContext { OrganizationId = stranger }, stranger, Token);

        using var finance = CreateClient(Roles.Finance);
        using var response = await finance.GetAsync(
            new Uri(SoldRangeUri("refunds") + $"&venueId={theirs.VenueId}", UriKind.Relative), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TaxReview_ListsPaidFlaggedOrdersAcrossPages()
    {
        _factory.ConfigurationOverrides["Tax:Rates:US-NY"] = "10";

        var first = await BuyAsync(quantity: 1);
        var second = await BuyAsync(quantity: 2);
        await BuyAsync(quantity: 1);

        // No tax service is wired up yet, so nothing sets the flag on its own.
        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var ids = new[] { first.OrderId, second.OrderId };

            foreach (var order in await context.Orders.Where(o => ids.Contains(o.Id)).ToListAsync(Token))
            {
                order.FlagForTaxReview().IsSuccess.ShouldBeTrue();
            }

            await context.SaveChangesAsync(Token);
        }

        await _factory.CopyToReportingAsync(Token);

        using var finance = CreateClient(Roles.Finance);

        var page = await finance.GetTicketingJsonAsync<Page<TaxReviewRow>>(
            "/api/v1/reports/tax-review?limit=1", Token);

        page!.Items.ShouldHaveSingleItem().OrderId.ShouldBe(first.OrderId, "oldest first");
        page.NextCursor.ShouldNotBeNull();

        var last = await finance.GetTicketingJsonAsync<Page<TaxReviewRow>>(
            $"/api/v1/reports/tax-review?limit=1&cursor={page.NextCursor}", Token);

        var row = last!.Items.ShouldHaveSingleItem();
        row.OrderId.ShouldBe(second.OrderId);
        row.TaxCharged.ShouldBe(5.00m);
        row.Total.ShouldBe(55.00m);
        last.NextCursor.ShouldBeNull();
    }

    [Fact]
    public async Task Sales_RebuildingTwice_DoesNotDoubleTheFigures()
    {
        // The property that makes recomputing safer than incrementing: a pass is idempotent, so a
        // retry, an overlap between the short and nightly passes, or a restarted worker cannot
        // inflate anybody's takings.
        await BuyAsync(quantity: 2);

        await RebuildAsync();
        await RebuildAsync();
        await RebuildAsync();

        var report = await SalesAsync(SalesGrouping.Day);

        report.Rows.ShouldHaveSingleItem().Units.ShouldBe(2);
    }

    [Fact]
    public async Task Sales_GroupedByTicketType_SplitsTheSameTotal()
    {
        await BuyAsync(quantity: 4);
        await RebuildAsync();

        var byDay = await SalesAsync(SalesGrouping.Day);
        var byType = await SalesAsync(SalesGrouping.TicketType);

        // Regrouping must not change what was sold, only how it is cut.
        byType.Rows.Sum(row => row.Units).ShouldBe(byDay.Rows.Sum(row => row.Units));
        byType.Rows.ShouldHaveSingleItem().TicketTypeId.ShouldBe(_ticketTypeId);
    }

    [Fact]
    public async Task Sales_ARefund_ComesBackOnTheDayOfTheSale()
    {
        var purchase = await BuyAsync(quantity: 2);

        using var finance = CreateClient(Roles.Finance);
        await RefundAsync(finance, purchase.OrderId, [purchase.TicketIds[0]]);

        await RebuildAsync();

        var report = await SalesAsync(SalesGrouping.Day);
        var row = report.Rows.ShouldHaveSingleItem();

        // The sale still happened; the money came back against the day it happened on, which is
        // why a rollup pass rebuilds several days rather than only today.
        row.Units.ShouldBe(2);
        row.Refunded.ShouldBe(25.00m);
    }

    [Fact]
    public async Task Sales_AfterAnExchange_CountTheReplacementAndTheFeeOnce()
    {
        _factory.ConfigurationOverrides["Tax:Rates:US-NY"] = "10";
        await SetExchangeFeeAsync(7.50m);

        // Two at 27.50 with tax, and one of them moves to another slot at the same price.
        var purchase = await BuyAsync(quantity: 2);
        var target = await AddSlotAsync(_productId);
        await ExchangeAsync(purchase.OrderId, purchase.TicketIds[0], target, _ticketTypeId);
        await RebuildAsync();

        var row = (await SalesAsync(SalesGrouping.Day)).Rows.ShouldHaveSingleItem();
        row.Units.ShouldBe(2, "the buyer still holds two tickets");
        row.Net.ShouldBe(62.50m, "55.00 for the tickets and 7.50 to move one");
        (row.Gross - row.Discounts + row.Fees + row.Tax).ShouldBe(row.Net);

        await using var context = _fixture.CreateContext(Tenant());
        row.Net.ShouldBe(
            (await context.Orders.AsNoTracking().SingleAsync(o => o.Id == purchase.OrderId, Token)).Total);

        var bySlot = (await SalesAsync(SalesGrouping.Slot)).Rows;
        bySlot.Single(r => r.SlotId == _slotId).Units.ShouldBe(1);
        bySlot.Single(r => r.SlotId == _slotId).Net.ShouldBe(27.50m);
        bySlot.Single(r => r.SlotId == target).Units.ShouldBe(1);
        bySlot.Single(r => r.SlotId == target).Net.ShouldBe(35.00m);
    }

    [Fact]
    public async Task Sales_AfterAnExchangeIntoACheaperTicket_TakeTheDifferenceOffOnce()
    {
        var purchase = await BuyAsync(quantity: 1);
        Guid childId;

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var child = TicketType.Create(
                _organizationId, _productId, "CHILD", "Child", Money.Of(10.00m, Currency.Usd), 1, 50).Value;

            context.TicketTypes.Add(child);
            await context.SaveChangesAsync(Token);
            childId = child.Id;
        }

        await ExchangeAsync(
            purchase.OrderId, purchase.TicketIds[0], await AddSlotAsync(_productId), childId);
        await RebuildAsync();

        var row = (await SalesAsync(SalesGrouping.Day)).Rows.ShouldHaveSingleItem();
        row.Units.ShouldBe(1);
        row.Net.ShouldBe(10.00m, "25.00 paid and 15.00 given back");
        row.Refunded.ShouldBe(0m);
    }

    [Fact]
    public async Task Sales_AfterExchangingTheSameTicketTwice_ShowOnlyWhereItEndedUp()
    {
        var purchase = await BuyAsync(quantity: 1);
        var second = await AddSlotAsync(_productId);
        var third = await AddSlotAsync(_productId);

        var moved = await ExchangeAsync(purchase.OrderId, purchase.TicketIds[0], second, _ticketTypeId);
        await ExchangeAsync(purchase.OrderId, moved, third, _ticketTypeId);
        await RebuildAsync();

        var row = (await SalesAsync(SalesGrouping.Slot)).Rows.ShouldHaveSingleItem();
        row.SlotId.ShouldBe(third);
        row.Units.ShouldBe(1);
        row.Net.ShouldBe(25.00m);
    }

    [Fact]
    public async Task InventoryUtilization_AfterAnExchange_StillAgreesWithTheTickets()
    {
        var purchase = await BuyAsync(quantity: 2);
        var target = await AddSlotAsync(_productId);
        await ExchangeAsync(purchase.OrderId, purchase.TicketIds[0], target, _ticketTypeId);

        await _factory.CopyToReportingAsync(Token);

        using var finance = CreateClient(Roles.Finance);
        var report = await finance.GetTicketingJsonAsync<ReportResponse<InventoryUtilizationRow>>(
            SlotRangeUri("inventory-utilization"), Token);

        report!.Rows.Count.ShouldBe(2);
        report.Rows.ShouldAllBe(row => row.Sold == 1 && row.LiveTickets == 1);
    }

    [Fact]
    public async Task Sales_OutsideTheRange_IsNotCounted()
    {
        await BuyAsync(quantity: 1);
        await RebuildAsync();

        var past = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-30);

        var report = await SalesAsync(SalesGrouping.Day, past, past.AddDays(1));

        report.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task Sales_OfAnOrganizationWithoutFigures_CoverItsWholeHistory()
    {
        // As in a new reporting database: the orders are there, and older than any pass looks back.
        await BuyAsync(quantity: 1);
        var longAgo = DateTimeOffset.UtcNow.AddDays(-200);

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE Orders SET ConfirmedAt = {longAgo} WHERE OrganizationId = {_organizationId}",
                Token);
        }

        await RebuildAsync();

        var day = DateOnly.FromDateTime(longAgo.UtcDateTime);
        (await SalesAsync(SalesGrouping.Day, day.AddDays(-1), day))
            .Rows.ShouldHaveSingleItem().Units.ShouldBe(1);
    }

    [Fact]
    public async Task Sales_WithABackwardsRange_Is422()
    {
        using var finance = CreateClient(Roles.Finance);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        using var response = await finance.GetAsync(
            SalesUri(today, today.AddDays(-1), SalesGrouping.Day),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(Domain.Reporting.ReportingErrors.RangeInvalid.Code);
    }

    [Fact]
    public async Task Sales_OverMoreThanAYear_Is422()
    {
        using var finance = CreateClient(Roles.Finance);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        using var response = await finance.GetAsync(
            SalesUri(today.AddDays(-400), today, SalesGrouping.Day),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Redemptions_CountSoldAdmittedAndNoShows()
    {
        var purchase = await BuyAsync(quantity: 3);

        // One of the three turns up.
        await RedeemAsync(purchase.TicketIds[0]);

        var report = await RedemptionsAsync();
        var row = report.Rows.Single(r => r.SlotId == _slotId);

        row.Sold.ShouldBe(3);
        row.Admitted.ShouldBe(1);
        row.NoShows.ShouldBe(2, "issued but never scanned");
    }

    [Fact]
    public async Task Redemptions_CountASecondScanAsADuplicate()
    {
        var purchase = await BuyAsync(quantity: 1);

        await ScanTwiceAsync(purchase.TicketIds[0]);

        var report = await RedemptionsAsync();
        var row = report.Rows.Single(r => r.SlotId == _slotId);

        row.Admitted.ShouldBe(1, "invariant 2: exactly one scan admits");
        row.DuplicateScans.ShouldBe(1);
        row.RejectedScans.ShouldBeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task InventoryUtilization_ShowsSoldAgainstLiveTickets()
    {
        await BuyAsync(quantity: 2);

        await _factory.CopyToReportingAsync(Token);

        using var finance = CreateClient(Roles.Finance);

        var report = await finance.GetTicketingJsonAsync<ReportResponse<InventoryUtilizationRow>>(
            SlotRangeUri("inventory-utilization"),
            Token);

        var row = report!.Rows.Single(r => r.SlotId == _slotId && r.ChannelId == null);

        row.Sold.ShouldBe(2);

        // The spec section 12.7 drift check: the pool's counter and the admissions that exist must
        // agree, and any difference is a bug rather than a rounding artefact.
        row.LiveTickets.ShouldBe(row.Sold);
    }

    [Fact]
    public async Task Reports_RequireFinanceOrOrgAdmin()
    {
        // A ProductManager edits the catalogue; the takings are Finance's.
        using var manager = CreateClient(Roles.ProductManager);

        using var response = await manager.GetAsync(SoldRangeUri("sales"), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Sales_ForAnotherOrganization_SeesNothing()
    {
        await BuyAsync(quantity: 2);
        await RebuildAsync();

        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(),
                roles: [Roles.Finance]));

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var report = await stranger.GetTicketingJsonAsync<ReportResponse<SalesReportRow>>(
            SalesUri(today.AddDays(-2), today, SalesGrouping.Day),
            Token);

        // The reporting SQL bypasses the EF query filter by design, so the tenant guard is in the
        // WHERE clause and this is what proves it is actually there.
        report!.Rows.ShouldBeEmpty();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    /// <summary>A range covering the days a sale lands on.</summary>
    private static Uri SoldRangeUri(string report)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        return RangeUri(report, today.AddDays(-2), today.AddDays(1));
    }

    /// <summary>
    /// A range covering the seeded slot itself, which is 30 days out.
    /// </summary>
    /// <remarks>
    /// The redemption and inventory reports bucket by the slot's own local date rather than by
    /// when anything was sold or scanned — a gate report is read against the performance it
    /// belongs to. So they need the slot's date, not today's, and asking for today's returns an
    /// empty report that looks exactly like a broken query.
    /// </remarks>
    private static Uri SlotRangeUri(string report)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        return RangeUri(report, today.AddDays(28), today.AddDays(32));
    }

    private static Uri RangeUri(string report, DateOnly from, DateOnly to) => new(
        $"/api/v1/reports/{report}?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}",
        UriKind.Relative);

    private static Uri SalesUri(DateOnly from, DateOnly to, SalesGrouping groupBy) => new(
        $"/api/v1/reports/sales?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}&groupBy={groupBy}",
        UriKind.Relative);

    private HttpClient CreateClient(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(organizationId: _organizationId, roles: [role]));

        return client;
    }

    private static async Task RefundAsync(
        HttpClient client,
        Guid orderId,
        IReadOnlyList<Guid> ticketIds)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/orders/{orderId}/refunds")
        {
            Content = JsonContent.Create(new RefundRequest(ticketIds, "changed their mind")),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        using var response = await client.SendAsync(request, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    /// <summary>Admits a ticket through the guarded statement the gate uses.</summary>
    /// <remarks>
    /// Driven through the repository rather than over HTTP because the seeded slot is 30 days
    /// out: a scan at the wall clock would answer NotYetValid, which is correct and nothing to do
    /// with what this test is about. Same approach SlotCancellationFlowTests takes.
    /// </remarks>
    private async Task RedeemAsync(Guid ticketId)
    {
        await using var context = _fixture.CreateContext(Tenant());
        var ticket = await context.Tickets.SingleAsync(t => t.Id == ticketId, Token);

        await using var scope = _factory.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITicketRedemptionRepository>();

        var admitted = await repository.TryRedeemAsync(
            ticket.Code, ticket.Version, _venueId, ticket.ValidFrom.AddMinutes(1), Token);

        admitted.ShouldNotBeNull("the test needs a genuinely redeemed ticket");
    }

    /// <summary>
    /// Scans one ticket twice through the real service, so both rows reach the report.
    /// </summary>
    /// <remarks>
    /// This needs its own host, and the reasons are worth stating because they look like
    /// workarounds and are not. A gate's venue comes from its token's <c>venue_id</c> claim and
    /// nothing else (M5's decision), so a service resolved outside a request has to be given one;
    /// ADR 0007 permits <c>TenantOverride</c> for exactly that and forbids it for endpoint tests,
    /// which is why it is confined to this factory rather than set on the shared one. And the
    /// seeded slot is 30 days out, so the clock has to be inside the ticket's entry window or
    /// both scans answer <c>NotYetValid</c> and the report would be asserting on the wrong
    /// refusal.
    ///
    /// Going through <see cref="RedemptionService"/> rather than the repository matters: the
    /// repository owns the guarded UPDATE, but it is the service that writes the
    /// <c>Redemption</c> row for every scan including the refused ones, and those rows are what a
    /// gate report is made of.
    /// </remarks>
    private async Task ScanTwiceAsync(Guid ticketId)
    {
        string code;
        int version;
        DateTimeOffset validFrom;

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var ticket = await context.Tickets.AsNoTracking()
                .SingleAsync(t => t.Id == ticketId, Token);

            code = ticket.Code;

            // The version has to be the ticket's own. Omitting it reads as a barcode issued
            // before a reissue, and the scan correctly answers Superseded rather than admitting.
            version = ticket.Version;
            validFrom = ticket.ValidFrom;
        }

        await using var gateHost = new TicketingApiFactory
        {
            Clock = new FakeTimeProvider(validFrom.AddMinutes(1)),
            TenantOverride = new TestTenantContext
            {
                OrganizationId = _organizationId,
                VenueId = _venueId,
            },
        };

        gateHost.ConfigurationOverrides["ConnectionStrings:Ticketing"] = _fixture.ConnectionString;

        await using var scope = gateHost.Services.CreateAsyncScope();
        var redemptions = scope.ServiceProvider.GetRequiredService<RedemptionService>();

        var first = await redemptions.ScanAsync(
            new RedeemRequest(null, code, version, "gate-1", "North", false), Token);

        first.IsSuccess.ShouldBeTrue();
        first.Value.Result.ShouldBe(RedemptionResult.Accepted);

        var second = await redemptions.ScanAsync(
            new RedeemRequest(null, code, version, "gate-1", "North", false), Token);

        second.IsSuccess.ShouldBeTrue();
        second.Value.Result.ShouldBe(
            RedemptionResult.AlreadyRedeemed,
            "invariant 2: the second scan of one ticket is refused");
    }

    private async Task<Guid> AddSlotAsync(Guid productId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var start = DateTimeOffset.UtcNow.AddDays(31);
        var slot = Slot.Create(
            _organizationId, productId, start, start.AddHours(2), null, start).Value;

        context.Slots.Add(slot);
        context.InventoryPools.Add(InventoryPool.Open(_organizationId, slot.Id, 10).Value);
        await context.SaveChangesAsync(Token);

        return slot.Id;
    }

    private async Task SetExchangeFeeAsync(decimal fee)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var product = await context.Products.SingleAsync(p => p.Id == _productId, Token);
        product.SetExchangeFee(fee).IsSuccess.ShouldBeTrue();

        await context.SaveChangesAsync(Token);
    }

    /// <summary>Exchanges one ticket, paying whatever is owed, and returns its replacement.</summary>
    private async Task<Guid> ExchangeAsync(
        Guid orderId,
        Guid ticketId,
        Guid targetSlotId,
        Guid ticketTypeId)
    {
        using var support = CreateClient(Roles.Support);
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/api/v1/orders/{orderId}/exchanges")
        {
            Content = JsonContent.Create(
                new ExchangeRequest([ticketId], targetSlotId, ticketTypeId, "buyer asked to move")),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        using var response = await support.SendAsync(request, Token);
        response.IsSuccessStatusCode.ShouldBeTrue();
        var exchange = (await response.Content.ReadTicketingJsonAsync<ExchangeResponse>(Token))!;

        await using var context = _fixture.CreateContext(Tenant());

        if (exchange.ClientSecret is not null)
        {
            await SettleAsync((await context.Payments.AsNoTracking()
                .SingleAsync(p => p.ExchangeId == exchange.Id, Token)).ProviderRef);
        }

        return (await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.ExchangedFromTicketId == ticketId, Token)).Id;
    }

    private async Task AddPriceRuleAsync(string label, PricingStage stage, decimal percent)
    {
        using var manager = CreateClient(Roles.ProductManager);
        using var response = await manager.PostAsJsonAsync(
            $"/api/v1/products/{_productId}/price-rules",
            new CreatePriceRuleRequest(label, stage, PriceRuleKind.Percentage, percent),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    private async Task<Purchase> BuyAsync(
        int quantity,
        Guid? slotId = null,
        Guid? ticketTypeId = null)
    {
        using var buyer = CreateClient(Roles.BoxOffice);

        var cart = await CheckoutHelper.CreateCartAsync(buyer, Token);
        await CheckoutHelper.AddItemAsync(
            buyer, cart, slotId ?? _slotId, ticketTypeId ?? _ticketTypeId, quantity, Token);
        var orderId = await CheckoutHelper.CheckoutAsync(buyer, cart, Token);

        string providerRef;

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            providerRef = (await context.Payments.AsNoTracking()
                .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
        }

        await SettleAsync(providerRef);

        var tickets = await buyer.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token);

        return new Purchase(orderId, [.. tickets!.Select(t => t.Id)]);
    }

    private async Task SettleAsync(string providerRef)
    {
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
    }

    private sealed record Purchase(Guid OrderId, IReadOnlyList<Guid> TicketIds);

    private async Task RebuildAsync()
    {
        await _factory.CopyToReportingAsync(Token);

        await using var scope = _factory.Services.CreateAsyncScope();
        var reporting = scope.ServiceProvider.GetRequiredService<IReportingRepository>();

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        // The same call the worker's pass makes, over the same span.
        await reporting.RebuildSalesRollupsAsync(
            _organizationId,
            today.AddDays(-3),
            today.AddDays(1),
            DateTimeOffset.UtcNow,
            Token);
    }

    private async Task<ReportResponse<SalesReportRow>> SalesAsync(
        SalesGrouping groupBy,
        DateOnly? from = null,
        DateOnly? to = null)
    {
        using var finance = CreateClient(Roles.Finance);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var report = await finance.GetTicketingJsonAsync<ReportResponse<SalesReportRow>>(
            SalesUri(from ?? today.AddDays(-2), to ?? today.AddDays(1), groupBy),
            Token);

        return report!;
    }

    private async Task<ReportResponse<RedemptionReportRow>> RedemptionsAsync()
    {
        await _factory.CopyToReportingAsync(Token);

        using var finance = CreateClient(Roles.Finance);

        var report = await finance.GetTicketingJsonAsync<ReportResponse<RedemptionReportRow>>(
            SlotRangeUri("redemptions"),
            Token);

        return report!;
    }

    private sealed record ProblemDocument(string? Code, int? Status);
}
