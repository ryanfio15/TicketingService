using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Orders;
using Ticketing.Application.Payments;
using Ticketing.Application.Pricing;
using Ticketing.Application.Reconciliation;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.Infrastructure.Persistence;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>
/// Orders whose events are on two databases (docs/design/phase2-scale-out.md section 7).
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SplitOrderTests(DatabaseFixture fixture) : SplitOrderTestBase(fixture)
{
    /// <summary>Which events' tickets are gone when the payment arrives.</summary>
    public enum Gone
    {
        None,
        Home,
        Away,
        Both,
    }

    [Fact]
    public async Task Pay_ForEventsOnTwoShards_SellsBothAndIssuesEachTicketBesideItsEvent()
    {
        var orderId = await CheckOutBothAsync(quantity: 2);
        (await OrderAsync(orderId)).Total.Amount.ShouldBe("100.00");

        (await DeliverAsync(await SettleAsync(Home, orderId))).ShouldBe(HttpStatusCode.OK);

        await ShouldBeSoldAsync(orderId, Gone.None, quantity: 2);

        var tickets = await TicketsAsync(orderId);
        tickets.Count.ShouldBe(4);

        // The ticket for the event elsewhere works like any other.
        await OpenGatesAsync(Away);
        var token = await TokenAsync(tickets.First(ticket => ticket.SlotId == Away.SlotId).Id);
        (await ScanAsync(new RedeemRequest(token, null, null, "gate-1", "A")))
            .ShouldBe(RedemptionResult.Accepted);
    }

    [Theory]
    [InlineData(Gone.None, true)]
    [InlineData(Gone.None, false)]
    [InlineData(Gone.Home, true)]
    [InlineData(Gone.Away, false)]
    [InlineData(Gone.Both, true)]
    public async Task Pay_KilledAtEveryPoint_StillEndsCorrect(Gone gone, bool workerFirst)
    {
        var point = 0;

        do
        {
            point++;
            point.ShouldBeLessThan(90, "the test sells one ticket for each point, and there are 100");

            var orderId = await CheckOutBothAsync(quantity: 1);
            await LoseAsync(orderId, gone);
            var body = await SettleAsync(Home, orderId);

            Killer.KillAt(point);
            var answer = await DeliverAsync(body);
            var killed = Killer.IsDead;
            Killer.Restart();

            // The provider sends the event again only if it was not told it arrived. The worker looks for
            // unfinished orders either way, and either may come first.
            if (workerFirst)
            {
                await RunWorkerAsync(orderId);
            }

            if (answer != HttpStatusCode.OK)
            {
                (await DeliverAsync(body)).ShouldBe(HttpStatusCode.OK);
            }

            await RunWorkerAsync(orderId);
            await SendStuckRefundsAsync(orderId);

            await ShouldBeSoldAsync(orderId, gone, quantity: 1, $"killed at point {point}");

            if (!killed)
            {
                break;
            }
        }
        while (true);

        // Fewer would mean the killer was not in the way of anything.
        point.ShouldBeGreaterThan(20);
        TestContext.Current.TestOutputHelper?.WriteLine($"{point - 1} points");
    }

    [Fact]
    public async Task Pay_DeliveredTenTimesAtOnce_SellsOnce()
    {
        var orderId = await CheckOutBothAsync(quantity: 1);
        var first = await SettleAsync(Home, orderId);

        // Separate events about one payment, so the inbox does not recognise them as repeats.
        var bodies = new List<string> { first };
        for (var i = 0; i < 9; i++)
        {
            bodies.Add(await SettleAsync(Home, orderId));
        }

        await Task.WhenAll(bodies.Select(body => DeliverAsync(body)));
        await RunWorkerAsync(orderId);

        await ShouldBeSoldAsync(orderId, Gone.None, quantity: 1);
    }

    [Fact]
    public async Task Pay_WhileOneShardIsDown_KeepsTheMoneyAndFinishesLater()
    {
        var orderId = await CheckOutBothAsync(quantity: 1);
        var body = await SettleAsync(Home, orderId);

        await using (var broken = CreateCutOffFactory())
        {
            (await DeliverAsync(body, broken)).ShouldBe(HttpStatusCode.OK);
        }

        (await OrderAsync(orderId)).Status.ShouldBe(OrderStatus.PendingPayment);

        await using (var context = On(Home.Shard))
        {
            var waiting = await context.ShardTasks
                .SingleAsync(t => t.OrderId == orderId && t.Outcome == null, Token);
            waiting.AttemptCount.ShouldBe(1);
            waiting.LastError.ShouldNotBeNullOrEmpty();
        }

        await RunWorkerAsync(orderId);

        await ShouldBeSoldAsync(orderId, Gone.None, quantity: 1);
    }

    [Fact]
    public async Task Begin_WhileTheOrderIsBeingExpired_SavesNothing()
    {
        // The two touch different rows: tasks for one, the order's status for the other. Both committing
        // would leave an expired order whose tickets are then sold.
        var orderId = await CheckOutBothAsync(quantity: 1);

        await using var paying = await CreateWorkerScopeAsync();
        var order = (await paying.ServiceProvider.GetRequiredService<IOrderRepository>()
            .GetCrossTenantAsync(orderId, Token))!;
        paying.ServiceProvider.GetRequiredService<SplitOrderService>().Begin(order, DateTimeOffset.UtcNow);

        await using (var expiring = On(Home.Shard))
        {
            (await expiring.Orders.SingleAsync(o => o.Id == orderId, Token)).Expire()
                .IsSuccess.ShouldBeTrue();
            await expiring.SaveChangesAsync(Token);
        }

        (await paying.ServiceProvider.GetRequiredService<IUnitOfWork>().TrySaveChangesAsync(Token))
            .ShouldBeFalse();

        await using var context = On(Home.Shard);
        (await context.ShardTasks.AnyAsync(t => t.OrderId == orderId, Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task Reconcile_WhenTheWebhookNeverArrived_ConfirmsTheOrder()
    {
        var orderId = await CheckOutBothAsync(quantity: 1);
        await SettleAsync(Home, orderId);
        await AgeAsync(orderId);

        await ReconcileAsync();

        await ShouldBeSoldAsync(orderId, Gone.None, quantity: 1);
    }

    [Fact]
    public async Task Reconcile_WhenTheBuyerNeverPaid_ReleasesTheUnitsOnBothShards()
    {
        var orderId = await CheckOutBothAsync(quantity: 1);
        await AgeAsync(orderId);

        // One event's tickets are still held, so the buyer may still pay.
        await SetHoldsAsync(orderId, Home, HoldStatus.Expired);
        await ReconcileAsync();
        (await OrderAsync(orderId)).Status.ShouldBe(OrderStatus.PendingPayment);

        await SetHoldsAsync(orderId, Away, HoldStatus.Expired);
        await ReconcileAsync();
        (await OrderAsync(orderId)).Status.ShouldBe(OrderStatus.Expired);
        (await StockAsync(Home)).ShouldBe((0, 0));
        (await StockAsync(Away)).ShouldBe((0, 0));
    }

    [Fact]
    public async Task Checkout_WhenBothEventsAreFree_IssuesTheTicketsWithoutAPayment()
    {
        foreach (var sold in new[] { Home, Away })
        {
            await using var context = On(sold.Shard);
            await context.TicketTypes
                .Where(t => t.Id == sold.TicketTypeId)
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.BasePriceAmount, 0m), Token);
        }

        var orderId = await CheckOutBothAsync(quantity: 1, price: 0m);

        (await OrderAsync(orderId)).Status.ShouldBe(OrderStatus.Confirmed);
        (await TicketsAsync(orderId)).Count.ShouldBe(2);
        (await StockAsync(Home)).ShouldBe((0, 1));
        (await StockAsync(Away)).ShouldBe((0, 1));
    }

    [Fact]
    public async Task Quote_ForEventsOnTwoShards_PricesEachWithItsOwnEvent()
    {
        using var response = await Admin.PostAsJsonAsync(
            "/api/v1/quotes",
            new QuoteRequest([
                new QuoteLineRequest(Away.SlotId, Away.TicketTypeId, 1),
                new QuoteLineRequest(Home.SlotId, Home.TicketTypeId, 3)]),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
        var quote = (await response.Content.ReadTicketingJsonAsync<QuoteResponse>(Token))!;

        quote.Total.Amount.ShouldBe("100.00");
        quote.Lines.Select(line => line.SlotId).ShouldBe([Away.SlotId, Home.SlotId]);
    }

    [Fact]
    public async Task Checkout_WhenTheOtherEventsHoldLapsed_IsRefused()
    {
        var cartId = await FillCartAsync(quantity: 1);

        await using (var context = On(Away.Shard))
        {
            await context.Holds
                .Where(h => h.SlotId == Away.SlotId)
                .ExecuteUpdateAsync(set => set.SetProperty(h => h.Status, HoldStatus.Expired), Token);
        }

        using var response = await PostAsync($"/api/v1/carts/{cartId}/checkout", new { });

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Token)).ShouldContain(OrderErrors.HoldLapsed.Code);
    }

    /// <summary>Lets the holds of one or both events lapse, before the sweep has seen them.</summary>
    private async Task LoseAsync(Guid orderId, Gone gone)
    {
        if (gone is Gone.Home or Gone.Both)
        {
            await SetHoldsAsync(orderId, Home, HoldStatus.Active);
        }

        if (gone is Gone.Away or Gone.Both)
        {
            await SetHoldsAsync(orderId, Away, HoldStatus.Active);
        }
    }

    /// <summary>Makes an order's holds for an event out of date, and swept if they end up Expired.</summary>
    private async Task SetHoldsAsync(Guid orderId, Event sold, HoldStatus status)
    {
        List<Guid> holds;

        await using (var here = On(Home.Shard))
        {
            holds = [.. (await here.Orders.SingleAsync(o => o.Id == orderId, Token)).Lines
                .Where(line => line.SlotId == sold.SlotId)
                .Select(line => line.HoldId)];
        }

        await using var there = On(sold.Shard);
        await there.Holds.Where(h => holds.Contains(h.Id)).ExecuteUpdateAsync(
            set => set
                .SetProperty(h => h.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))
                .SetProperty(h => h.Status, status),
            Token);

        if (status == HoldStatus.Expired)
        {
            await there.InventoryPools.Where(p => p.SlotId == sold.SlotId).ExecuteUpdateAsync(
                set => set.SetProperty(p => p.Held, p => p.Held - 1), Token);
        }
    }

    private async Task AgeAsync(Guid orderId)
    {
        await using var context = On(Home.Shard);
        await context.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(
            set => set.SetProperty(o => o.CreatedAt, DateTimeOffset.UtcNow.AddMinutes(-30)), Token);
    }

    private async Task ReconcileAsync()
    {
        await using var scope = await CreateWorkerScopeAsync();
        await scope.ServiceProvider.GetRequiredService<OrderReconciler>()
            .ReconcileAsync(TimeSpan.FromMinutes(10), batchSize: 50, maxBatches: 100, Token);
    }

    /// <summary>Money, units and tickets agree, on every database the order touched.</summary>
    private async Task ShouldBeSoldAsync(Guid orderId, Gone gone, int quantity, string? because = null)
    {
        var refunded = gone switch
        {
            Gone.None => 0m,
            Gone.Both => 50m * quantity,
            _ => 25m * quantity,
        };

        await using var here = On(Home.Shard);
        var order = await here.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);
        var payment = await here.Payments.AsNoTracking().SingleAsync(p => p.OrderId == orderId, Token);
        var refunds = await here.Refunds.AsNoTracking().Where(r => r.OrderId == orderId).ToListAsync(Token);

        order.Status.ShouldBe(
            gone switch
            {
                Gone.None => OrderStatus.Confirmed,
                Gone.Both => OrderStatus.RefundedUnavailable,
                _ => OrderStatus.PartiallyRefunded,
            },
            because);

        payment.RefundedAmount.ShouldBe(refunded, because);
        refunds.Sum(r => r.Amount).ShouldBe(refunded, because);
        refunds.ShouldAllBe(r => r.Status == RefundStatus.Succeeded, because);

        (await RefundedByProviderAsync(payment.ProviderRef)).ShouldBe(refunded, because);

        (await here.ShardTasks.CountAsync(t => t.OrderId == orderId && t.CompletedAt == null, Token))
            .ShouldBe(0, because);

        var id = orderId.ToString();
        var events = await here.OutboxMessages.AsNoTracking()
            .Where(m => m.Payload.Contains(id) && m.Type != "order.created")
            .Select(m => m.Type)
            .ToListAsync(Token);
        events.ShouldBe(
            gone switch
            {
                Gone.None => ["order.confirmed"],
                Gone.Both => ["order.refunded_unavailable"],
                _ => ["order.confirmed", "order.refunded"],
            },
            ignoreOrder: true,
            because);

        foreach (var (sold, isGone) in new[]
        {
            (Home, gone is Gone.Home or Gone.Both),
            (Away, gone is Gone.Away or Gone.Both),
        })
        {
            await using var there = On(sold.Shard);

            var tickets = await there.Tickets.CountAsync(
                t => t.OrderId == orderId && t.SlotId == sold.SlotId, Token);
            tickets.ShouldBe(isGone ? 0 : quantity, because);

            // Every unit sold has a ticket, whichever order it belongs to, and nothing is left on hold.
            var pool = await there.InventoryPools.AsNoTracking()
                .SingleAsync(p => p.SlotId == sold.SlotId, Token);
            pool.Held.ShouldBe(0, because);
            pool.Sold.ShouldBe(
                await there.Tickets.CountAsync(t => t.SlotId == sold.SlotId, Token), because);
        }
    }
}
