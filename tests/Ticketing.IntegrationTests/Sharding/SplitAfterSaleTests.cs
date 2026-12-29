using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Orders;
using Ticketing.Application.Reconciliation;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>
/// Refunds, voids and cancelled events for orders whose events are on two databases (ADR 0020).
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SplitAfterSaleTests(DatabaseFixture fixture) : SplitOrderTestBase(fixture)
{
    [Fact]
    public async Task Refund_OfATicketForEachEvent_TakesBothBackAndPaysOnce()
    {
        var orderId = await BuyBothAsync(quantity: 2);
        var tickets = await TicketsAsync(orderId);
        Guid[] chosen =
        [
            tickets.First(t => t.SlotId == Home.SlotId).Id,
            tickets.First(t => t.SlotId == Away.SlotId).Id,
        ];

        using var response = await RefundAsync(orderId, chosen);

        response.StatusCode.ShouldBe(
            HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Token));
        var refund = (await response.Content.ReadTicketingJsonAsync<RefundResponse>(Token))!;
        refund.Status.ShouldBe(RefundStatus.Succeeded);
        refund.Amount.Amount.ShouldBe("50.00");
        refund.TicketIds.ShouldBe(chosen, ignoreOrder: true);
        await ShouldAgreeAsync(orderId, refunded: 50m, home: 1, away: 1);

        using var again = await RefundAsync(orderId, chosen);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await ShouldAgreeAsync(orderId, refunded: 50m, home: 1, away: 1);
    }

    [Fact]
    public async Task Refund_KilledAtEveryPoint_StillEndsCorrect()
    {
        await AtEveryPointAsync(async (point, because) =>
        {
            var orderId = await BuyBothAsync(quantity: 1);
            var chosen = (await TicketsAsync(orderId)).Select(ticket => ticket.Id).ToArray();

            Killer.KillAt(point);

            try
            {
                (await RefundAsync(orderId, chosen)).Dispose();
            }
            catch (HttpRequestException) when (Killer.IsDead)
            {
                // Stopped while answering: the caller sees a broken connection.
            }

            var killed = Killer.IsDead;
            Killer.Restart();

            await RunWorkerAsync(orderId);
            await SendStuckRefundsAsync(orderId);

            if ((await OrderAsync(orderId)).Status == OrderStatus.Confirmed)
            {
                // Stopped before anything was saved, so nothing may have happened.
                await ShouldAgreeAsync(orderId, refunded: 0m, home: 1, away: 1, because);
                using var again = await RefundAsync(orderId, chosen);
                again.StatusCode.ShouldBe(HttpStatusCode.Created, because);
            }

            await ShouldAgreeAsync(orderId, refunded: 50m, home: 0, away: 0, because);

            return killed;
        });
    }

    [Fact]
    public async Task Refund_FiveTimesAtOnce_PaysOnce()
    {
        var orderId = await BuyBothAsync(quantity: 2);
        var chosen = (await TicketsAsync(orderId)).DistinctBy(t => t.SlotId).Select(t => t.Id).ToArray();

        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            using var response = await RefundAsync(orderId, chosen);

            return response.StatusCode;
        }));

        answers.Count(code => code == HttpStatusCode.Created).ShouldBeLessThanOrEqualTo(1);
        await RunWorkerAsync(orderId);
        await SendStuckRefundsAsync(orderId);
        await ShouldAgreeAsync(orderId, refunded: 50m, home: 1, away: 1);
    }

    [Fact]
    public async Task Refund_WhenOneTicketIsUsedMeanwhile_PaysOnlyForTheOther()
    {
        var orderId = await BuyBothAsync(quantity: 1);
        var tickets = await TicketsAsync(orderId);

        // Used after the refund was checked, which is why this does not go through the API.
        await OpenGatesAsync(Away);
        var used = tickets.Single(ticket => ticket.SlotId == Away.SlotId);
        (await ScanAsync(new RedeemRequest(await TokenAsync(used.Id), null, null, "gate-1", "A")))
            .ShouldBe(RedemptionResult.Accepted);

        await using (var scope = await CreateWorkerScopeAsync())
        {
            var order = (await scope.ServiceProvider.GetRequiredService<IOrderRepository>()
                .GetCrossTenantAsync(orderId, Token))!;
            var refund = await scope.ServiceProvider.GetRequiredService<SplitRefundService>().RefundAsync(
                order,
                new TakeBack(
                    "changed their mind",
                    "support",
                    [.. tickets.Select(ticket => new ReturnedTicket(
                        ticket.Id,
                        ticket.SlotId,
                        order.Lines.Single(line => line.SlotId == ticket.SlotId).HoldId,
                        25m,
                        0m))]),
                Token);

            refund.Value.Amount.ShouldBe(25m);
            refund.Value.Tickets.ShouldHaveSingleItem().TicketId.ShouldNotBe(used.Id);
        }

        await ShouldAgreeAsync(orderId, refunded: 25m, home: 0, away: 1);
    }

    [Fact]
    public async Task Void_OfATicketWhoseOrderIsElsewhere_ReturnsItsUnitAndNoMoney()
    {
        var orderId = await BuyBothAsync(quantity: 2);
        var ticket = (await TicketsAsync(orderId)).First(t => t.SlotId == Away.SlotId);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await PostAsync(
                $"/api/v1/tickets/{ticket.Id}/void", new VoidTicketRequest(VoidReasonCode.Fraud, null));
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await ShouldAgreeAsync(orderId, refunded: 0m, home: 2, away: 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelEvent_KilledAtEveryPoint_StillEndsCorrect(bool isAway)
    {
        var cancelled = isAway ? Away : Home;

        await AtEveryPointAsync(async (point, because) =>
        {
            var orderId = await BuyBothAsync(quantity: 1);
            await CancelAsync(cancelled);

            Killer.KillAt(point);

            try
            {
                await CleanUpAsync(cancelled);
            }
            catch (Exception) when (Killer.IsDead)
            {
                // The worker logs it and comes back.
            }

            var killed = Killer.IsDead;
            Killer.Restart();

            await CleanUpAsync(cancelled);
            await RunWorkerAsync(orderId);
            await SendStuckRefundsAsync(orderId);

            await ShouldAgreeAsync(
                orderId, refunded: 25m, home: isAway ? 1 : 0, away: isAway ? 0 : 1, because);
            await ShouldBeCleanedUpAsync(cancelled, countsRefunds: isAway, because);
            await PutBackOnSaleAsync(cancelled);

            return killed;
        });
    }

    [Fact]
    public async Task CancelEvent_WhileTheOrderWaitsForItsOtherEvent_RefundsItOnceItIsConfirmed()
    {
        var orderId = await CheckOutBothAsync(quantity: 1);
        var body = await SettleAsync(Home, orderId);

        await using (var broken = CreateCutOffFactory())
        {
            (await DeliverAsync(body, broken)).ShouldBe(HttpStatusCode.OK);
        }

        // Paid, with a ticket for one event and no answer yet about the other.
        await CancelAsync(Home);
        await CleanUpAsync(Home);
        (await OrderAsync(orderId)).Status.ShouldBe(OrderStatus.PendingPayment);

        await RunWorkerAsync(orderId);

        await ShouldAgreeAsync(orderId, refunded: 25m, home: 0, away: 1);
        await ShouldBeCleanedUpAsync(Home, countsRefunds: true);
    }

    [Fact]
    public async Task StockCheck_ForTicketsWhoseOrderIsElsewhere_FindsOnlyRealDifferences()
    {
        await BuyBothAsync(quantity: 2);

        await using (var context = On(Away.Shard))
        {
            // The check looks only at events that have started.
            await context.Slots.Where(s => s.Id == Away.SlotId).ExecuteUpdateAsync(
                set => set.SetProperty(s => s.StartsAt, DateTimeOffset.UtcNow.AddHours(-1)), Token);
        }

        (await DriftAsync()).ShouldBeNull();

        await using (var context = On(Away.Shard))
        {
            await context.Tickets.Where(t => t.SlotId == Away.SlotId).Take(1).ExecuteDeleteAsync(Token);
        }

        var drift = await DriftAsync();
        drift.ShouldNotBeNull();
        (drift.Sold, drift.LiveTickets).ShouldBe((2, 1));
    }

    /// <summary>Repeats a scenario, stopped one point later each time, until nothing stops it any more.</summary>
    private static async Task AtEveryPointAsync(Func<int, string, Task<bool>> scenario)
    {
        var point = 0;

        do
        {
            point++;
            point.ShouldBeLessThan(200, "it should have run out of points by now");
        }
        while (await scenario(point, $"killed at point {point}"));

        // Fewer would mean the killer was not in the way of anything.
        point.ShouldBeGreaterThan(15);
        TestContext.Current.TestOutputHelper?.WriteLine($"{point - 1} points");
    }

    private async Task<Guid> BuyBothAsync(int quantity)
    {
        var orderId = await CheckOutBothAsync(quantity);
        (await DeliverAsync(await SettleAsync(Home, orderId))).ShouldBe(HttpStatusCode.OK);

        return orderId;
    }

    private Task<HttpResponseMessage> RefundAsync(Guid orderId, IReadOnlyList<Guid> ticketIds) =>
        PostAsync($"/api/v1/orders/{orderId}/refunds", new RefundRequest(ticketIds, "changed their mind"));

    private async Task CancelAsync(Event sold)
    {
        using var response = await Admin.PostAsJsonAsync(
            $"/api/v1/slots/{sold.SlotId}/cancel", new CancelSlotRequest("Storm"), Token);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    /// <summary>One pass of the worker's clean-up of a cancelled event.</summary>
    private async Task CleanUpAsync(Event sold)
    {
        await using var scope = await CreateWorkerScopeAsync(sold);
        await scope.ServiceProvider.GetRequiredService<SlotCancellationProcessor>()
            .ProcessSlotAsync(sold.SlotId, 100, Token);
    }

    private async Task ShouldBeCleanedUpAsync(Event sold, bool countsRefunds, string? because = null)
    {
        await using var context = On(sold.Shard);
        var cancellation = await context.SlotCancellations.AsNoTracking()
            .SingleAsync(c => c.SlotId == sold.SlotId, Token);

        cancellation.Status.ShouldBe(SlotCancellationStatus.Completed, because);
        cancellation.VoidedCount.ShouldBe(1, because);

        if (countsRefunds)
        {
            (cancellation.RefundedOrderCount, cancellation.FailedRefundCount).ShouldBe((1, 0), because);
        }
    }

    /// <summary>An event is cancelled once, but this is about many orders.</summary>
    private async Task PutBackOnSaleAsync(Event sold)
    {
        await using var context = On(sold.Shard);
        await context.SlotCancellations.Where(c => c.SlotId == sold.SlotId).ExecuteDeleteAsync(Token);
        await context.Slots.Where(s => s.Id == sold.SlotId).ExecuteUpdateAsync(
            set => set.SetProperty(s => s.Status, SlotStatus.Scheduled), Token);
    }

    private async Task<InventoryDrift?> DriftAsync()
    {
        await using var scope = await CreateWorkerScopeAsync(Away);
        var drifts = await scope.ServiceProvider.GetRequiredService<IReconciliationRepository>()
            .ListInventoryDriftAsync(Token);

        return drifts.SingleOrDefault(drift => drift.SlotId == Away.SlotId);
    }

    /// <summary>Money, units and tickets agree on both databases, and nothing is left to do.</summary>
    private async Task ShouldAgreeAsync(
        Guid orderId,
        decimal refunded,
        int home,
        int away,
        string? because = null)
    {
        await using var here = On(Home.Shard);
        var order = await here.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);
        var payment = await here.Payments.AsNoTracking().SingleAsync(p => p.OrderId == orderId, Token);
        var refunds = await here.Refunds.AsNoTracking().Where(r => r.OrderId == orderId).ToListAsync(Token);

        order.RefundedAmount.ShouldBe(refunded, because);
        order.Status.ShouldBe(
            refunded == 0m ? OrderStatus.Confirmed
                : refunded == order.Total ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded,
            because);
        payment.RefundedAmount.ShouldBe(refunded, because);
        refunds.Sum(r => r.Amount).ShouldBe(refunded, because);
        refunds.ShouldAllBe(r => r.Status == RefundStatus.Succeeded, because);
        (await RefundedByProviderAsync(payment.ProviderRef)).ShouldBe(refunded, because);

        var id = orderId.ToString();
        (await here.OutboxMessages.CountAsync(
                m => m.Type == "order.refunded" && m.Payload.Contains(id), Token))
            .ShouldBe(refunds.Count, because);

        var takenBack = new List<Guid>();

        foreach (var (sold, live) in new[] { (Home, home), (Away, away) })
        {
            await using var there = On(sold.Shard);

            (await there.ShardTasks.CountAsync(t => t.OrderId == orderId && t.CompletedAt == null, Token))
                .ShouldBe(0, because);

            var tickets = await there.Tickets.AsNoTracking()
                .Where(t => t.OrderId == orderId && t.SlotId == sold.SlotId).ToListAsync(Token);
            tickets.Count(IsLive).ShouldBe(live, because);
            takenBack.AddRange(tickets.Where(t => !IsLive(t)).Select(t => t.Id));

            // Every unit sold has a live ticket, whichever order it belongs to.
            (await StockAsync(sold)).ShouldBe(
                (0, (await there.Tickets.AsNoTracking().Where(t => t.SlotId == sold.SlotId).ToListAsync(Token))
                    .Count(IsLive)),
                because);
        }

        if (refunded > 0m)
        {
            refunds.SelectMany(r => r.Tickets).Select(t => t.TicketId)
                .ShouldBe(takenBack, ignoreOrder: true, because);
        }

        static bool IsLive(Ticket ticket) => ticket.Status is TicketStatus.Issued or TicketStatus.Redeemed;
    }
}
