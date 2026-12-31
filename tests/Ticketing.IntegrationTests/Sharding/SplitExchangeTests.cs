using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Orders;
using Ticketing.Application.Payments;
using Ticketing.Application.Reconciliation;
using Ticketing.Application.Reporting;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Pricing;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>Exchanges between events that are on different databases (ADR 0022).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SplitExchangeTests(DatabaseFixture fixture) : SplitOrderTestBase(fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exchange_BetweenShards_ReplacesTheTicketsAndTheNewOnesCanBeRefunded(bool isToAway)
    {
        var (from, to) = isToAway ? (Home, Away) : (Away, Home);
        var orderId = await BuyBothAsync(quantity: 2);
        var given = (await TicketsAsync(orderId)).First(t => t.SlotId == from.SlotId);

        var exchange = await ExchangeAsync(orderId, given.Id, to);

        exchange.Status.ShouldBe(ExchangeStatus.Applied);
        var issued = exchange.IssuedTicketIds.ShouldHaveSingleItem();
        var tickets = await TicketsAsync(orderId);
        tickets.Single(t => t.Id == given.Id).Status.ShouldBe(TicketStatus.Exchanged);
        var replacement = tickets.Single(t => t.Id == issued);
        (replacement.Status, replacement.SlotId).ShouldBe((TicketStatus.Issued, to.SlotId));

        await using (var there = On(to.Shard))
        {
            (await there.Tickets.SingleAsync(t => t.Id == issued, Token)).ExchangedFromTicketId.ShouldBe(given.Id);
        }

        (await StockAsync(from)).ShouldBe((0, 1));
        (await StockAsync(to)).ShouldBe((0, 3));

        using var refunded = await RefundAsync(orderId, [issued]);
        refunded.StatusCode.ShouldBe(HttpStatusCode.Created, await refunded.Content.ReadAsStringAsync(Token));
        (await StockAsync(to)).ShouldBe((0, 2));
        (await OrderAsync(orderId)).Status.ShouldBe(OrderStatus.PartiallyRefunded);
    }

    [Fact]
    public async Task Exchange_WithinTheOtherShard_ReplacesTheTicket()
    {
        // Neither the old ticket nor the new one is on the order's database.
        var orderId = await BuyBothAsync(quantity: 1);
        var given = (await TicketsAsync(orderId)).Single(t => t.SlotId == Away.SlotId);

        (await ExchangeAsync(orderId, given.Id, Away)).Status.ShouldBe(ExchangeStatus.Applied);

        (await StockAsync(Away)).ShouldBe((0, 1));
        (await TicketsAsync(orderId)).Count(t => t.Status == TicketStatus.Issued).ShouldBe(2);
    }

    [Fact]
    public async Task Exchange_IntoACheaperTicketKilledAtEveryPoint_StillEndsCorrect()
    {
        // One is sold for every point, and there are more than a hundred.
        await using (var there = On(Away.Shard))
        {
            await there.InventoryPools.Where(p => p.SlotId == Away.SlotId).ExecuteUpdateAsync(
                set => set.SetProperty(p => p.Capacity, 1_000), Token);
        }

        await SetAwayPriceAsync(10m);

        await AtEveryPointAsync(async (point, because) =>
        {
            var order = await BuyAsync(Home, quantity: 1);
            var given = (await TicketsAsync(order.Id)).Single().Id;

            Killer.KillAt(point);

            try
            {
                (await StartAsync(order.Id, given, Away)).Dispose();
            }
            catch (HttpRequestException) when (Killer.IsDead)
            {
                // Stopped while answering: the caller sees a broken connection.
            }

            var killed = Killer.IsDead;
            Killer.Restart();

            // Nothing is owed for this one, so it must not be taken for one that nobody paid.
            await ReconcileTwoHoursLaterAsync(order.Id);
            await RunWorkerAsync(order.Id);
            await SendStuckRefundsAsync(order.Id);

            if (await IsLiveAsync(Home, given))
            {
                // Stopped before anything was saved, so nothing may have happened.
                await ShouldAgreeAsync(order.Id, given, isReplaced: false, total: 25m, returned: 0m, because);
                await ExpireHoldsAsync();
                (await ExchangeAsync(order.Id, given, Away)).Status.ShouldBe(ExchangeStatus.Applied, because);
            }

            await ShouldAgreeAsync(order.Id, given, isReplaced: true, total: 10m, returned: 15m, because);

            return killed;
        });
    }

    [Fact]
    public async Task PayTopUp_KilledAtEveryPoint_StillEndsCorrect()
    {
        await SetAwayPriceAsync(40m);

        await AtEveryPointAsync(async (point, because) =>
        {
            var (orderId, given, exchange) = await StartDearerAsync();
            var body = await PayTopUpAsync(exchange.Id);

            Killer.KillAt(point);

            try
            {
                await DeliverAsync(body);
            }
            catch (HttpRequestException) when (Killer.IsDead)
            {
                // The provider sees a broken connection and delivers it again.
            }

            var killed = Killer.IsDead;
            Killer.Restart();
            await RunWorkerAsync(orderId);
            (await DeliverAsync(body)).ShouldBe(HttpStatusCode.OK, because);
            await RunWorkerAsync(orderId);

            await ShouldAgreeAsync(orderId, given, isReplaced: true, total: 40m, returned: 0m, because);

            return killed;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PayTopUp_WhenTheExchangeCanNoLongerHappen_KeepsTheTicketAndReturnsTheMoney(
        bool isOldTicketUsed)
    {
        await SetAwayPriceAsync(40m);
        var (orderId, given, exchange) = await StartDearerAsync();

        if (isOldTicketUsed)
        {
            await OpenGatesAsync(Home);
            (await ScanAsync(new RedeemRequest(await TokenAsync(given), null, null, "gate-1", "A")))
                .ShouldBe(RedemptionResult.Accepted);
        }
        else
        {
            await ExpireHoldsAsync();
        }

        var body = await PayTopUpAsync(exchange.Id);
        (await DeliverAsync(body)).ShouldBe(HttpStatusCode.OK);
        (await DeliverAsync(body)).ShouldBe(HttpStatusCode.OK);

        await ShouldAgreeAsync(orderId, given, isReplaced: false, total: 25m, returned: 15m);
        (await StockAsync(Away)).ShouldBe((0, 0));
        await using var here = On(Home.Shard);
        (await here.Exchanges.SingleAsync(e => e.Id == exchange.Id, Token)).Status
            .ShouldBe(ExchangeStatus.Cancelled);
    }

    [Fact]
    public async Task PayTopUp_WhileTheOtherShardIsDown_FinishesLaterAndIsNotGivenUp()
    {
        await SetAwayPriceAsync(40m);
        var (orderId, given, exchange) = await StartDearerAsync();
        var body = await PayTopUpAsync(exchange.Id);

        await using (var broken = CreateCutOffFactory())
        {
            (await DeliverAsync(body, broken)).ShouldBe(HttpStatusCode.OK);
        }

        // Two hours later an exchange that was never paid for would be given up.
        await ReconcileTwoHoursLaterAsync(orderId);
        await RunWorkerAsync(orderId);

        await ShouldAgreeAsync(orderId, given, isReplaced: true, total: 40m, returned: 0m);
    }

    [Fact]
    public async Task Reconcile_WhenTheTopUpWasNeverPaid_ReleasesTheUnitsOnTheOtherShard()
    {
        await SetAwayPriceAsync(40m);
        var (orderId, given, exchange) = await StartDearerAsync();
        (await StockAsync(Away)).ShouldBe((1, 0));

        await ReconcileTwoHoursLaterAsync(orderId);

        (await StockAsync(Away)).ShouldBe((0, 0));
        await ShouldAgreeAsync(orderId, given, isReplaced: false, total: 25m, returned: 0m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelEvent_WhileAnExchangeIntoItIsInterrupted_LeavesEitherTheTicketOrTheMoney(
        bool isToAway)
    {
        var (from, to) = isToAway ? (Home, Away) : (Away, Home);

        await AtEveryPointAsync(async (point, because) =>
        {
            // Of the second order, the ticket for the cancelled event is refunded in any case.
            var orderId = isToAway ? (await BuyAsync(Home, quantity: 1)).Id : await BuyBothAsync(quantity: 1);
            var given = (await TicketsAsync(orderId)).Single(t => t.SlotId == from.SlotId).Id;

            Killer.KillAt(point);

            try
            {
                (await StartAsync(orderId, given, to)).Dispose();
            }
            catch (HttpRequestException) when (Killer.IsDead)
            {
                // Stopped while answering.
            }

            var killed = Killer.IsDead;
            Killer.Restart();

            using (var cancel = await Admin.PostAsJsonAsync(
                $"/api/v1/slots/{to.SlotId}/cancel", new CancelSlotRequest("Storm"), Token))
            {
                cancel.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            }

            await CleanUpAsync(to);
            await RunWorkerAsync(orderId);
            await CleanUpAsync(to);
            await RunWorkerAsync(orderId);
            await SendStuckRefundsAsync(orderId);

            var isLive = await IsLiveAsync(from, given);
            var refunded = (isToAway ? 0m : 25m) + (isLive ? 0m : 25m);
            (await OrderAsync(orderId)).RefundedAmount.ToMoney().Value.Amount.ShouldBe(refunded, because);
            (await TicketsAsync(orderId)).Count(t => t.Status == TicketStatus.Issued)
                .ShouldBe(isLive ? 1 : 0, because);

            await using var there = On(to.Shard);
            await there.SlotCancellations.Where(c => c.SlotId == to.SlotId).ExecuteDeleteAsync(Token);
            await there.Slots.Where(s => s.Id == to.SlotId).ExecuteUpdateAsync(
                set => set.SetProperty(s => s.Status, Domain.Catalog.SlotStatus.Scheduled), Token);

            return killed;
        });
    }

    [Fact]
    public async Task Void_OfATicketTheOrderDoesNotKnowYet_IsRefusedUntilItDoes()
    {
        var order = await BuyAsync(Home, quantity: 1);
        var exchange = await ExchangeAsync(order.Id, (await TicketsAsync(order.Id)).Single().Id, Away);

        // As it is between the last step and the order's own commit.
        await using (var here = On(Home.Shard))
        {
            await here.Database.ExecuteSqlAsync(
                $"DELETE FROM OrderLines WHERE OrderId = {order.Id} AND SlotId = {Away.SlotId}", Token);
        }

        using var response = await PostAsync(
            $"/api/v1/tickets/{exchange.IssuedTicketIds.Single()}/void",
            new VoidTicketRequest(VoidReasonCode.IssuedInError, null));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Token)).ShouldContain(ExchangeErrors.InProgress.Code);
        (await StockAsync(Away)).ShouldBe((0, 1));
    }

    [Fact]
    public async Task PayTopUp_DeliveredTenTimesAtOnce_ReplacesTheTicketOnce()
    {
        await SetAwayPriceAsync(40m);
        var (orderId, given, exchange) = await StartDearerAsync();
        var first = await PayTopUpAsync(exchange.Id);

        // Different events about one payment, so that the inbox does not stop them.
        await Task.WhenAll(Enumerable.Range(0, 10).Select(number => DeliverAsync(
            first.Replace("evt_", $"evt_{number}", StringComparison.Ordinal))));
        await RunWorkerAsync(orderId);

        await ShouldAgreeAsync(orderId, given, isReplaced: true, total: 40m, returned: 0m);
        await using var here = On(Home.Shard);
        (await here.ShardTasks.CountAsync(t => t.OrderId == orderId, Token)).ShouldBe(3);
    }

    [Fact]
    public async Task Exchange_FiveTimesAtOnce_ReplacesTheTicketOnce()
    {
        var order = await BuyAsync(Home, quantity: 1);
        var given = (await TicketsAsync(order.Id)).Single().Id;

        await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(async _ => (await StartAsync(order.Id, given, Away)).Dispose()));
        await RunWorkerAsync(order.Id);

        await ShouldAgreeAsync(order.Id, given, isReplaced: true, total: 25m, returned: 0m);
        (await StockAsync(Away)).ShouldBe((0, 1));
    }

    [Fact]
    public async Task Exchange_OfTicketsOnTwoShards_IsRefusedAndHoldsNothing()
    {
        var orderId = await BuyBothAsync(quantity: 1);

        using var response = await PostAsync(
            $"/api/v1/orders/{orderId}/exchanges",
            new ExchangeRequest(
                [.. (await TicketsAsync(orderId)).Select(t => t.Id)], Away.SlotId, Away.TicketTypeId, "x"));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync(Token)).ShouldContain(ExchangeErrors.OneEventAtATime.Code);
        (await StockAsync(Away)).ShouldBe((0, 1));
    }

    [Fact]
    public async Task Exchange_IntoAnotherCurrency_IsRefusedAndHoldsNothing()
    {
        var order = await BuyAsync(Home, quantity: 1);
        var given = (await TicketsAsync(order.Id)).Single().Id;
        await SetAwayPriceAsync(25m, "EUR");

        using var response = await StartAsync(order.Id, given, Away);

        (await response.Content.ReadAsStringAsync(Token)).ShouldContain(PricingErrors.CurrencyMismatch.Code);
        (await StockAsync(Away)).ShouldBe((0, 0));
    }

    [Fact]
    public async Task Exchange_AcrossShards_AgreesWithTheStockCheckAndTheReports()
    {
        var order = await BuyAsync(Home, quantity: 1);
        await ExchangeAsync(order.Id, (await TicketsAsync(order.Id)).Single().Id, Away);

        await Factory.CopyToReportingAsync(Token);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var stock = (await Admin.GetTicketingJsonAsync<ReportResponse<InventoryUtilizationRow>>(
            $"/api/v1/reports/inventory-utilization?from={today:yyyy-MM-dd}&to={today.AddDays(40):yyyy-MM-dd}",
            Token))!;
        stock.Rows.ShouldAllBe(row => row.Sold == row.LiveTickets);
        stock.Rows.Single(row => row.SlotId == Away.SlotId).Sold.ShouldBe(1);

        foreach (var sold in new[] { Home, Away })
        {
            await using (var context = On(sold.Shard))
            {
                // The check looks only at events that have started.
                await context.Slots.Where(s => s.Id == sold.SlotId).ExecuteUpdateAsync(
                    set => set.SetProperty(s => s.StartsAt, DateTimeOffset.UtcNow.AddHours(-1)), Token);
            }

            await using var scope = await CreateWorkerScopeAsync(sold);
            (await scope.ServiceProvider.GetRequiredService<IReconciliationRepository>()
                .ListInventoryDriftAsync(Token)).ShouldNotContain(drift => drift.SlotId == sold.SlotId);
        }
    }

    private Task<HttpResponseMessage> StartAsync(Guid orderId, Guid ticketId, Event to) =>
        PostAsync(
            $"/api/v1/orders/{orderId}/exchanges",
            new ExchangeRequest([ticketId], to.SlotId, to.TicketTypeId, "another night"));

    private async Task<ExchangeResponse> ExchangeAsync(Guid orderId, Guid ticketId, Event to)
    {
        using var response = await StartAsync(orderId, ticketId, to);
        response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync(Token));

        return (await response.Content.ReadTicketingJsonAsync<ExchangeResponse>(Token))!;
    }

    private async Task<(Guid OrderId, Guid Given, ExchangeResponse Exchange)> StartDearerAsync()
    {
        var order = await BuyAsync(Home, quantity: 1);
        var given = (await TicketsAsync(order.Id)).Single().Id;
        var exchange = await ExchangeAsync(order.Id, given, Away);
        exchange.Status.ShouldBe(ExchangeStatus.AwaitingPayment);
        exchange.Difference.Amount.ShouldBe("15.00");

        return (order.Id, given, exchange);
    }

    private async Task<string> PayTopUpAsync(Guid exchangeId)
    {
        await using var here = On(Home.Shard);
        var providerRef = (await here.Payments.SingleAsync(p => p.ExchangeId == exchangeId, Token)).ProviderRef;
        FakePaymentGateway.Settle(providerRef);

        return FakePaymentGateway.WebhookBodyFor(providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));
    }

    private async Task SetAwayPriceAsync(decimal price, string currency = "USD")
    {
        await using var there = On(Away.Shard);
        await there.Database.ExecuteSqlAsync(
            $"UPDATE TicketTypes SET BasePriceAmount = {price}, BasePriceCurrency = {currency} WHERE Id = {Away.TicketTypeId}",
            Token);
    }

    /// <summary>The clean-up of expired holds, long after the holds were placed.</summary>
    private async Task ExpireHoldsAsync()
    {
        await using var scope = await CreateWorkerScopeAsync(Away);
        await scope.ServiceProvider.GetRequiredService<Ticketing.Application.Inventory.IInventoryRepository>()
            .ExpireHoldsAsync(DateTimeOffset.UtcNow.AddHours(1), 1_000, Token);
    }

    private async Task ReconcileTwoHoursLaterAsync(Guid orderId)
    {
        await using (var here = On(Home.Shard))
        {
            await here.Exchanges.Where(e => e.OrderId == orderId).ExecuteUpdateAsync(
                set => set.SetProperty(e => e.CreatedAt, DateTimeOffset.UtcNow.AddHours(-2)), Token);
        }

        await using var scope = await CreateWorkerScopeAsync();
        await scope.ServiceProvider.GetRequiredService<ExchangeReconciler>()
            .ReconcileAsync(TimeSpan.FromMinutes(10), 1_000, Token);
    }

    private async Task CleanUpAsync(Event cancelled)
    {
        await using var scope = await CreateWorkerScopeAsync(cancelled);
        await scope.ServiceProvider.GetRequiredService<SlotCancellationProcessor>()
            .ProcessSlotAsync(cancelled.SlotId, 100, Token);
    }

    private async Task<bool> IsLiveAsync(Event sold, Guid ticketId)
    {
        await using var context = On(sold.Shard);

        return (await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketId, Token)).Status
            is TicketStatus.Issued or TicketStatus.Redeemed;
    }

    /// <summary>Checks an order for one ticket, with or without its exchange, on both databases.</summary>
    private async Task ShouldAgreeAsync(
        Guid orderId,
        Guid given,
        bool isReplaced,
        decimal total,
        decimal returned,
        string? because = null)
    {
        (await IsLiveAsync(Home, given)).ShouldBe(!isReplaced, because);

        await using var here = On(Home.Shard);
        var order = await here.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);
        (order.Status, order.Total, order.Lines.Count)
            .ShouldBe((OrderStatus.Confirmed, total, isReplaced ? 2 : 1), because);
        (await here.ShardTasks.CountAsync(t => t.OrderId == orderId && t.CompletedAt == null, Token))
            .ShouldBe(0, because);
        (await here.Exchanges.CountAsync(
                e => e.OrderId == orderId && e.Status == ExchangeStatus.Applied, Token))
            .ShouldBe(isReplaced ? 1 : 0, because);

        var refunds = await here.Refunds.AsNoTracking().Where(r => r.OrderId == orderId).ToListAsync(Token);
        refunds.Sum(r => r.Amount).ShouldBe(returned, because);
        refunds.ShouldAllBe(r => r.Status == RefundStatus.Succeeded, because);

        var paidBack = 0m;
        foreach (var payment in await here.Payments.AsNoTracking()
            .Where(p => p.OrderId == orderId).ToListAsync(Token))
        {
            paidBack += await RefundedByProviderAsync(payment.ProviderRef);
        }

        paidBack.ShouldBe(returned, because);

        var id = orderId.ToString();
        (await here.OutboxMessages.CountAsync(m => m.Type == "ticket.exchanged" && m.Payload.Contains(id), Token))
            .ShouldBe(isReplaced ? 1 : 0, because);

        await using var there = On(Away.Shard);
        var issued = await there.Tickets.AsNoTracking().Where(t => t.OrderId == orderId).ToListAsync(Token);
        issued.Count.ShouldBe(isReplaced ? 1 : 0, because);
        issued.ShouldAllBe(t => t.ExchangedFromTicketId == given
            && order.Lines.Any(line => line.Id == t.OrderLineId && line.SlotId == t.SlotId));

        // Every unit sold has a live ticket, whichever order it belongs to.
        foreach (var (sold, context) in new[] { (Home, here), (Away, there) })
        {
            var live = (await context.Tickets.AsNoTracking()
                    .Where(t => t.SlotId == sold.SlotId).ToListAsync(Token))
                .Count(t => t.Status is TicketStatus.Issued or TicketStatus.Redeemed);
            (await StockAsync(sold)).Sold.ShouldBe(live, because);
        }
    }
}
