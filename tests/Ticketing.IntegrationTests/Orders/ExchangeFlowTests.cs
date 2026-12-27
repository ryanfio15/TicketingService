using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Orders;
using Ticketing.Application.Payments;
using Ticketing.Application.Reconciliation;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Webhooks;
using Ticketing.Infrastructure.Payments;
using Ticketing.Infrastructure.Persistence;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Orders;

/// <summary>Exchanges end to end (docs/design/phase1.md section 11).</summary>
/// <remarks>
/// The upcharge case is the one worth the setup: it cannot finish in one request, so it is driven
/// the whole way — request, provider intent, webhook — to prove the admissions move only once the
/// money has.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ExchangeFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _productId;
    private Guid _slotId;
    private Guid _adultId;
    private Guid _targetSlotId;

    public ExchangeFlowTests(DatabaseFixture fixture)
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
        _adultId = seeded.TicketTypeId;
        _targetSlotId = await AddSlotAsync(seeded.ProductId, capacity: 10);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Exchange_AtTheSamePrice_AppliesImmediately()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        using var response = await PostExchangeAsync(client, orderId, ticketIds, _targetSlotId);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, "nothing is owed, so nothing to pay");

        var exchange = (await response.Content.ReadTicketingJsonAsync<ExchangeResponse>(Token))!;

        exchange.Status.ShouldBe(ExchangeStatus.Applied);
        exchange.ClientSecret.ShouldBeNull();
        exchange.Difference.Amount.ShouldBe("0.00");
        exchange.IssuedTicketIds.Count.ShouldBe(1);

        await using var context = _fixture.CreateContext(Tenant());

        var old = await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketIds[0], Token);
        old.Status.ShouldBe(TicketStatus.Exchanged);

        var replacement = await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.Id == exchange.IssuedTicketIds[0], Token);

        replacement.Status.ShouldBe(TicketStatus.Issued);
        replacement.SlotId.ShouldBe(_targetSlotId);
        replacement.ExchangedFromTicketId.ShouldBe(
            ticketIds[0],
            "the chain is what lets support trace an admission back to the original sale");

        var origin = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId, Token);
        origin.Sold.ShouldBe(0, "the surrendered unit goes back to the slot it left");

        var target = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _targetSlotId, Token);
        target.Sold.ShouldBe(1, "the held unit on the target becomes a sale");
        target.Held.ShouldBe(0);

        // Queued under the name partners can subscribe to, naming both sets of tickets.
        var message = await context.OutboxMessages.AsNoTracking()
            .SingleAsync(m => m.Type == WebhookEventTypes.TicketExchanged, Token);

        message.Payload.ShouldContain(ticketIds[0].ToString());
        message.Payload.ShouldContain(replacement.Id.ToString());
    }

    [Fact]
    public async Task Exchange_WithAFee_AwaitsPaymentAndAppliesOnTheWebhook()
    {
        // The case that needs the saga. Until the provider confirms, the buyer keeps what they
        // already bought.
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        await SetExchangeFeeAsync(7.50m);

        using var response = await PostExchangeAsync(client, orderId, ticketIds, _targetSlotId);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var exchange = (await response.Content.ReadTicketingJsonAsync<ExchangeResponse>(Token))!;

        exchange.Status.ShouldBe(ExchangeStatus.AwaitingPayment);
        exchange.Difference.Amount.ShouldBe("7.50");
        exchange.ClientSecret.ShouldNotBeNullOrWhiteSpace();
        exchange.IssuedTicketIds.ShouldBeEmpty();

        await using (var before = _fixture.CreateContext(Tenant()))
        {
            var untouched = await before.Tickets.AsNoTracking()
                .SingleAsync(t => t.Id == ticketIds[0], Token);

            untouched.Status.ShouldBe(
                TicketStatus.Issued,
                "an unpaid exchange must leave the buyer able to use what they have");
        }

        await SettleTopUpAsync(exchange.Id);

        await using var context = _fixture.CreateContext(Tenant());

        var applied = await context.Exchanges.AsNoTracking()
            .SingleAsync(e => e.Id == exchange.Id, Token);

        applied.Status.ShouldBe(ExchangeStatus.Applied);

        var old = await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketIds[0], Token);
        old.Status.ShouldBe(TicketStatus.Exchanged);

        var replacements = await context.Tickets.AsNoTracking()
            .CountAsync(t => t.SlotId == _targetSlotId && t.Status == TicketStatus.Issued, Token);

        replacements.ShouldBe(1);

        var order = await context.Orders.AsNoTracking()
            .Include(o => o.Lines)
            .SingleAsync(o => o.Id == orderId, Token);

        order.Lines.Count.ShouldBe(2, "the replacement line joins the same order");
        order.Total.ShouldBe(32.50m, "25.00 paid plus the 7.50 difference");
    }

    [Fact]
    public async Task Exchange_IntoACheaperTicket_RefundsTheDifferenceOnce()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);
        var childId = await AddTicketTypeAsync(10.00m);

        using var response = await PostExchangeAsync(
            client, orderId, ticketIds, _targetSlotId, childId);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var exchange = (await response.Content.ReadTicketingJsonAsync<ExchangeResponse>(Token))!;
        exchange.Difference.Amount.ShouldBe("-15.00");

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var refund = await context.Refunds.AsNoTracking()
                .SingleAsync(r => r.OrderId == orderId, Token);
            refund.Amount.ShouldBe(15.00m);
            refund.Status.ShouldBe(RefundStatus.Succeeded);

            (await PaymentAsync(context, orderId)).RefundedAmount.ShouldBe(15.00m);

            var order = await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);
            order.Total.ShouldBe(10.00m);
            order.RefundedAmount.ShouldBe(0m, "the total already came down by the difference");

            (await context.OutboxMessages.AsNoTracking()
                .CountAsync(m => m.Type == WebhookEventTypes.OrderRefunded, Token)).ShouldBe(1);
        }

        // What is left is the replacement's own price, and it can still be refunded in full.
        using var rest = await PostRefundAsync(client, orderId, exchange.IssuedTicketIds);
        rest.StatusCode.ShouldBe(HttpStatusCode.Created);

        await using var after = _fixture.CreateContext(Tenant());
        (await PaymentAsync(after, orderId)).RefundedAmount.ShouldBe(25.00m);
        (await after.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token))
            .Status.ShouldBe(OrderStatus.Refunded);
    }

    [Fact]
    public async Task Exchange_WhenTheProviderRefusesTheRefund_StillAppliesAndQueuesItForFinance()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);
        var childId = await AddTicketTypeAsync(10.00m);

        FakePaymentGateway.RefuseRefunds = true;

        try
        {
            using var response = await PostExchangeAsync(
                client, orderId, ticketIds, _targetSlotId, childId);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            FakePaymentGateway.RefuseRefunds = false;
        }

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Refunds.AsNoTracking().SingleAsync(r => r.OrderId == orderId, Token))
            .Status.ShouldBe(RefundStatus.Failed);
    }

    [Fact]
    public async Task Exchange_OwingMoreThanTheCallerMayRefund_ChangesNothing()
    {
        // Support may give back up to 500. An exchange must not be the way around that.
        using var client = CreateClient(Roles.Support);
        var premiumId = await AddTicketTypeAsync(600.00m);
        var childId = await AddTicketTypeAsync(10.00m);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1, premiumId);

        using (var response = await PostExchangeAsync(
            client, orderId, ticketIds, _targetSlotId, childId))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token))!
                .Code.ShouldBe(RefundErrors.ExceedsAuthority.Code);
        }

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            (await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketIds[0], Token))
                .Status.ShouldBe(TicketStatus.Issued);
            (await context.InventoryPools.AsNoTracking()
                .SingleAsync(p => p.SlotId == _targetSlotId, Token)).Held.ShouldBe(0);
        }

        using var finance = CreateClient(Roles.Finance);
        using var allowed = await PostExchangeAsync(
            finance, orderId, ticketIds, _targetSlotId, childId);
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Refund_OfAnUpgradedTicket_ComesOutOfBothPayments()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, replacementId) = await BuyAndUpgradeAsync(client, 60.00m);

        using var refunded = await PostRefundAsync(client, orderId, [replacementId]);
        refunded.StatusCode.ShouldBe(HttpStatusCode.Created);

        await using var context = _fixture.CreateContext(Tenant());
        var refund = await context.Refunds.AsNoTracking().SingleAsync(r => r.OrderId == orderId, Token);
        refund.Status.ShouldBe(RefundStatus.Succeeded);
        refund.Payments.Select(p => p.Amount).ShouldBe([25.00m, 35.00m], ignoreOrder: true);

        var payments = await context.Payments.AsNoTracking()
            .Where(p => p.OrderId == orderId).ToListAsync(Token);
        payments.Count.ShouldBe(2);
        payments.ShouldAllBe(p => p.Status == PaymentStatus.Refunded);

        (await PaymentFindingsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Refund_WhenOnlyTheSecondPaymentIsRefused_KeepsTrackOfWhatWasReturned()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, replacementId) = await BuyAndUpgradeAsync(client, 60.00m);

        await using (var before = _fixture.CreateContext(Tenant()))
        {
            // Somebody has already returned the top-up by hand at the provider.
            var topUp = await before.Payments.AsNoTracking().SingleAsync(
                p => p.OrderId == orderId && p.Purpose == PaymentPurpose.ExchangeTopUp, Token);

            await using var scope = _factory.Services.CreateAsyncScope();
            (await scope.ServiceProvider.GetRequiredService<IPaymentGateway>().RefundAsync(
                topUp.ProviderRef, Money.Of(35.00m, Currency.Usd), "by-hand", Token))
                .IsSuccess.ShouldBeTrue();
        }

        using var refunded = await PostRefundAsync(client, orderId, [replacementId]);
        refunded.StatusCode.ShouldBe(HttpStatusCode.Created);

        await using var context = _fixture.CreateContext(Tenant());
        var refund = await context.Refunds.AsNoTracking().SingleAsync(r => r.OrderId == orderId, Token);
        refund.Status.ShouldBe(RefundStatus.Failed, "35.00 is still for finance to look at");
        refund.Payments.Single(p => p.SettledAt is not null).Amount.ShouldBe(25.00m);
        (await PaymentAsync(context, orderId)).RefundedAmount.ShouldBe(25.00m);
    }

    [Fact]
    public async Task Exchange_ToppedUpAfterTheUnitsAreGone_ReturnsTheMoneyAndKeepsTheTicket()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);
        var exchange = await StartUpgradeAsync(client, orderId, ticketIds, 60.00m);

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var holdId = (await context.Exchanges.AsNoTracking()
                .SingleAsync(e => e.Id == exchange.Id, Token)).HoldId;

            // What the expiry sweep does.
            await context.Holds.Where(h => h.Id == holdId).ExecuteUpdateAsync(
                set => set.SetProperty(h => h.Status, HoldStatus.Expired), Token);
            await context.InventoryPools.Where(p => p.SlotId == _targetSlotId).ExecuteUpdateAsync(
                set => set.SetProperty(p => p.Held, 0), Token);
        }

        await SettleTopUpAsync(exchange.Id);
        await ShouldBeCalledOffAsync(orderId, exchange.Id, TicketStatus.Issued, ticketIds[0]);

        // The provider may say so again, in a new event.
        await SettleTopUpAsync(exchange.Id);
        await ShouldBeCalledOffAsync(orderId, exchange.Id, TicketStatus.Issued, ticketIds[0]);
    }

    [Fact]
    public async Task Reconcile_WhenTheTopUpNotificationWasLost_FinishesTheExchangeOnce()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);
        var exchange = await StartUpgradeAsync(client, orderId, ticketIds, 60.00m);

        // Not paid yet, and not old enough to give up.
        (await ReconcileExchangesAsync()).ShouldBe(new ExchangeReconciliationResult(1, 0, 0));

        await PayTopUpWithoutNoticeAsync(exchange.Id);

        (await ReconcileExchangesAsync()).ShouldBe(new ExchangeReconciliationResult(1, 1, 0));
        (await ReconcileExchangesAsync()).Examined.ShouldBe(0);

        // The notification turns up after all.
        await SettleTopUpAsync(exchange.Id);

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Exchanges.AsNoTracking().SingleAsync(e => e.Id == exchange.Id, Token))
            .Status.ShouldBe(ExchangeStatus.Applied);
        (await context.Payments.AsNoTracking().SingleAsync(p => p.ExchangeId == exchange.Id, Token))
            .Status.ShouldBe(PaymentStatus.Succeeded);
        (await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.OrderId == orderId && t.Status == TicketStatus.Issued, Token))
            .ExchangedFromTicketId.ShouldBe(ticketIds[0]);
        (await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _targetSlotId, Token)).Sold.ShouldBe(1);
        (await PaymentFindingsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Reconcile_WhenTheTopUpWasNeverPaid_GivesUpAndRefundsALaterPayment()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);
        var exchange = await StartUpgradeAsync(client, orderId, ticketIds, 60.00m);

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            await context.Exchanges.Where(e => e.Id == exchange.Id).ExecuteUpdateAsync(
                set => set.SetProperty(
                    e => e.CreatedAt, DateTimeOffset.UtcNow - ExchangeReconciler.AbandonedAfter),
                Token);
        }

        (await ReconcileExchangesAsync()).ShouldBe(new ExchangeReconciliationResult(1, 0, 1));

        await SettleTopUpAsync(exchange.Id);

        await ShouldBeCalledOffAsync(orderId, exchange.Id, TicketStatus.Issued, ticketIds[0]);
    }

    [Fact]
    public async Task Exchange_ToppedUpAfterTheTicketWasRefunded_ReturnsTheMoneyAndTheUnits()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);
        var exchange = await StartUpgradeAsync(client, orderId, ticketIds, 60.00m);

        using (var refunded = await PostRefundAsync(client, orderId, ticketIds))
        {
            refunded.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        await SettleTopUpAsync(exchange.Id);

        await ShouldBeCalledOffAsync(orderId, exchange.Id, TicketStatus.Refunded, ticketIds[0]);
    }

    [Fact]
    public async Task Exchange_StartedTwiceForOneTicket_IssuesOneReplacement()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);
        var first = await StartUpgradeAsync(client, orderId, ticketIds, 60.00m);
        var second = await StartUpgradeAsync(client, orderId, ticketIds, 70.00m);

        await SettleTopUpAsync(first.Id);
        await SettleTopUpAsync(second.Id);

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Tickets.CountAsync(
            t => t.OrderId == orderId && t.Status == TicketStatus.Issued, Token)).ShouldBe(1);

        var target = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _targetSlotId, Token);
        target.Sold.ShouldBe(1);
        target.Held.ShouldBe(0);

        (await context.Payments.AsNoTracking().SingleAsync(p => p.ExchangeId == second.Id, Token))
            .Status.ShouldBe(PaymentStatus.Refunded);
        (await PaymentFindingsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Refund_AfterAToppedUpExchange_GoesAgainstTheOriginalPayment()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);
        await SetExchangeFeeAsync(7.50m);

        using var response = await PostExchangeAsync(client, orderId, ticketIds, _targetSlotId);
        var exchange = (await response.Content.ReadTicketingJsonAsync<ExchangeResponse>(Token))!;
        await SettleTopUpAsync(exchange.Id);

        Guid replacementId;
        await using (var context = _fixture.CreateContext(Tenant()))
        {
            replacementId = (await context.Tickets.AsNoTracking()
                .SingleAsync(t => t.ExchangedFromTicketId == ticketIds[0], Token)).Id;
        }

        using var refunded = await PostRefundAsync(client, orderId, [replacementId]);
        refunded.StatusCode.ShouldBe(HttpStatusCode.Created);

        await using var after = _fixture.CreateContext(Tenant());
        (await PaymentAsync(after, orderId)).RefundedAmount.ShouldBe(25.00m);
    }

    [Fact]
    public async Task Exchange_IntoAFullSlot_IsRefusedAndChangesNothing()
    {
        // Spec section 11 step 1: no inventory answers 409 with the originals untouched.
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        var fullSlot = await AddSlotAsync(_productId, capacity: 0);

        using var response = await PostExchangeAsync(client, orderId, ticketIds, fullSlot);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(ExchangeErrors.TargetUnavailable.Code);

        await using var context = _fixture.CreateContext(Tenant());
        var ticket = await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketIds[0], Token);

        ticket.Status.ShouldBe(TicketStatus.Issued);

        var exchanges = await context.Exchanges.CountAsync(e => e.OrderId == orderId, Token);
        exchanges.ShouldBe(0, "a refused exchange leaves no record to clean up");
    }

    [Fact]
    public async Task Exchange_OfARedeemedTicket_IsRefused()
    {
        using var client = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        await RedeemAsync(ticketIds[0]);

        using var response = await PostExchangeAsync(client, orderId, ticketIds, _targetSlotId);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(TicketErrors.AlreadyRedeemed.Code);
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

    private async Task<Guid> AddSlotAsync(Guid productId, int capacity)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var start = DateTimeOffset.UtcNow.AddDays(45);
        var slot = Slot.Create(
            _organizationId, productId, start, start.AddHours(2), null, start).Value;

        var pool = InventoryPool.Open(_organizationId, slot.Id, capacity).Value;

        context.Slots.Add(slot);
        context.InventoryPools.Add(pool);
        await context.SaveChangesAsync(Token);

        return slot.Id;
    }

    private async Task<Guid> AddTicketTypeAsync(decimal price)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var type = TicketType.Create(
            _organizationId,
            _productId,
            $"T{price:0}",
            $"Priced {price:0}",
            Money.Of(price, Currency.Usd),
            1,
            50).Value;

        context.TicketTypes.Add(type);
        await context.SaveChangesAsync(Token);

        return type.Id;
    }

    private async Task<ExchangeResponse> StartUpgradeAsync(
        HttpClient client,
        Guid orderId,
        IReadOnlyList<Guid> ticketIds,
        decimal price)
    {
        using var response = await PostExchangeAsync(
            client, orderId, ticketIds, _targetSlotId, await AddTicketTypeAsync(price));

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        return (await response.Content.ReadTicketingJsonAsync<ExchangeResponse>(Token))!;
    }

    private async Task<(Guid OrderId, Guid ReplacementId)> BuyAndUpgradeAsync(
        HttpClient client,
        decimal price)
    {
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);
        var exchange = await StartUpgradeAsync(client, orderId, ticketIds, price);
        await SettleTopUpAsync(exchange.Id);

        await using var context = _fixture.CreateContext(Tenant());

        return (orderId, (await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.ExchangedFromTicketId == ticketIds[0], Token)).Id);
    }

    /// <summary>The exchange is cancelled, its payment returned once, and nothing was issued.</summary>
    private async Task ShouldBeCalledOffAsync(
        Guid orderId,
        Guid exchangeId,
        TicketStatus originalStatus,
        Guid originalId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        (await context.Exchanges.AsNoTracking().SingleAsync(e => e.Id == exchangeId, Token))
            .Status.ShouldBe(ExchangeStatus.Cancelled);

        var ticket = await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.OrderId == orderId, Token);
        ticket.Id.ShouldBe(originalId);
        ticket.Status.ShouldBe(originalStatus);

        var target = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _targetSlotId, Token);
        target.Sold.ShouldBe(0);
        target.Held.ShouldBe(0);

        var topUp = await context.Payments.AsNoTracking()
            .SingleAsync(p => p.ExchangeId == exchangeId, Token);
        topUp.Status.ShouldBe(PaymentStatus.Refunded);

        var refunds = await context.Refunds.AsNoTracking()
            .Where(r => r.OrderId == orderId).ToListAsync(Token);
        refunds.SelectMany(r => r.Payments).Count(p => p.PaymentId == topUp.Id).ShouldBe(1);

        (await PaymentFindingsAsync()).ShouldBe(0);
    }

    /// <summary>Runs the daily payment check and counts what it raised for this organization.</summary>
    private async Task<int> PaymentFindingsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<ReconciliationService>()
            .ReconcilePaymentsAsync(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), Token);
        result.Ran.ShouldBeTrue();

        await using var context = _fixture.CreateContext(Tenant());

        return await context.ReconciliationFindings.CountAsync(
            f => f.OrganizationId == _organizationId && f.ResolvedAt == null, Token);
    }

    private static Task<Payment> PaymentAsync(TicketingDbContext context, Guid orderId) =>
        context.Payments.AsNoTracking().SingleAsync(
            p => p.OrderId == orderId && p.Purpose == PaymentPurpose.OrderCheckout, Token);

    private static async Task<HttpResponseMessage> PostRefundAsync(
        HttpClient client,
        Guid orderId,
        IReadOnlyList<Guid> ticketIds)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/api/v1/orders/{orderId}/refunds")
        {
            Content = JsonContent.Create(new RefundRequest(ticketIds, "buyer cancelled")),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return await client.SendAsync(request, Token);
    }

    private async Task SetExchangeFeeAsync(decimal fee)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var product = await context.Products.SingleAsync(p => p.Id == _productId, Token);
        product.SetExchangeFee(fee).IsSuccess.ShouldBeTrue();

        await context.SaveChangesAsync(Token);
    }

    private async Task<ExchangeReconciliationResult> ReconcileExchangesAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<ExchangeReconciler>()
            .ReconcileAsync(TimeSpan.Zero, batchSize: 50, Token);
    }

    /// <summary>The buyer pays, and the provider tells nobody.</summary>
    private async Task<string> PayTopUpWithoutNoticeAsync(Guid exchangeId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var providerRef = (await context.Payments.AsNoTracking()
            .SingleAsync(p => p.ExchangeId == exchangeId, Token)).ProviderRef;

        FakePaymentGateway.Settle(providerRef).ShouldBeTrue();

        return providerRef;
    }

    private async Task SettleTopUpAsync(Guid exchangeId)
    {
        var providerRef = await PayTopUpWithoutNoticeAsync(exchangeId);

        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        using var anonymous = _factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        using var response = await anonymous.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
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
        int quantity,
        Guid? ticketTypeId = null)
    {
        var cart = await CheckoutHelper.CreateCartAsync(client, Token);
        await CheckoutHelper.AddItemAsync(
            client, cart, _slotId, ticketTypeId ?? _adultId, quantity, Token);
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

    private Task<HttpResponseMessage> PostExchangeAsync(
        HttpClient client,
        Guid orderId,
        IReadOnlyList<Guid> ticketIds,
        Guid targetSlotId,
        Guid? ticketTypeId = null)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/orders/{orderId}/exchanges")
        {
            Content = JsonContent.Create(
                new ExchangeRequest(
                    ticketIds, targetSlotId, ticketTypeId ?? _adultId, "buyer asked to move")),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return client.SendAsync(request, Token);
    }

    private sealed record ProblemDocument(string? Code, int? Status);
}
