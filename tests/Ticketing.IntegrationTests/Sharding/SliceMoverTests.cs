using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Ticketing.Application.Orders;
using Ticketing.Application.Sharding;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Reporting;
using Ticketing.Infrastructure.Sharding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>An event moves to another database while it sells, and nothing is lost (ADR 0024).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SliceMoverTests(DatabaseFixture fixture) : SplitOrderTestBase(fixture)
{
    private static readonly string[] Names = [ShardCatalog.ControlName, "two", "three"];

    private readonly SliceMoverOptions _options = new() { GraceMilliseconds = 300, RetryAfterSeconds = 0 };

    private Event Sold => Away;

    private int Slice => RoutedId.SliceOf(Sold.ProductId);

    [Fact]
    public async Task SliceTable_ForEveryTableThatMoves_CopiesEveryColumnButTheNumbersOfTheDatabase()
    {
        await using var context = On(0);
        var tables = SliceTable.ListAll(context.Model);
        tables.Select(table => table.Table.Name).ShouldBeUnique();

        foreach (var entity in context.Model.GetEntityTypes())
        {
            var place = StoreObjectIdentifier.Create(entity, StoreObjectType.Table)!.Value;
            var isShared = SliceMap.Shared.Contains(entity.ClrType)
                || (entity.FindOwnership() is { } owner
                    && SliceMap.Shared.Contains(owner.PrincipalEntityType.ClrType));
            var moved = tables.SingleOrDefault(table => table.Table.Name == place.Name);
            (moved is null).ShouldBe(isShared, entity.ClrType.Name);

            if (moved is not null)
            {
                entity.GetProperties().Select(property => property.GetColumnName(place)!)
                    .Except(moved.Table.Columns)
                    .ShouldBeSubsetOf(["Sequence", "RowVersion"], entity.ClrType.Name);
            }
        }
    }

    [Fact]
    public async Task Move_OfAnEventWithSales_KeepsEverythingWorking()
    {
        var order = await BuyAsync(Sold, quantity: 3);
        var tickets = await TicketsAsync(order.Id);
        await OpenGatesAsync(Sold);
        var barcodes = await Task.WhenAll(tickets.Select(ticket => TokenAsync(ticket.Id)));
        (await ScanAsync(barcodes[0])).ShouldBe(RedemptionResult.Accepted);

        using (var refund = await PostAsync(
            $"/api/v1/orders/{order.Id}/refunds", new RefundRequest([tickets[1].Id], "changed their mind")))
        {
            refund.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        // One cart that is not finished, one order whose payment is announced only after the move.
        var cart = await OpenCartAsync(Sold);
        await CheckoutHelper.AddItemAsync(Admin, cart, Sold.SlotId, Sold.TicketTypeId, 2, Token);
        var unpaid = await CheckOutAsync(Sold, quantity: 1);
        var notice = await SettleAsync(Sold, unpaid);
        var before = await FingerprintAsync(shard: 2);

        (await MoveAsync(to: 1)).ShouldBe(SliceMoveState.Done);

        (await FingerprintAsync(shard: 1)).ShouldBe(before);
        (await OwnershipAsync(1)).ShouldBe(("Owned", 2));
        (await OwnershipAsync(2)).ShouldBe(("Moved", 1));

        (await OrderAsync(order.Id)).Total.ShouldBe(order.Total);
        (await ScanAsync(barcodes[0])).ShouldBe(RedemptionResult.AlreadyRedeemed);
        (await ScanAsync(barcodes[2])).ShouldBe(RedemptionResult.Accepted);
        await NotifyAsync(notice);
        await NotifyAsync(notice);
        (await OrderAsync(unpaid)).Status.ShouldBe(OrderStatus.Confirmed);
        (await TicketsAsync(unpaid)).Count.ShouldBe(1);
        await CheckoutHelper.CheckoutAsync(Admin, cart, Token);
        await BuyAsync(Sold with { Shard = 1 }, quantity: 4);

        // 3 - 1 refunded + 1 + 4, and the cart's 2 are still held.
        (await PoolAsync(1)).ShouldBe((2, 7));

        // Hidden, so nothing on the old shard can touch it.
        await using var old = On(2);
        (await old.Orders.CountAsync(Token)).ShouldBe(0);
        (await old.Tickets.CountAsync(Token)).ShouldBe(0);
    }

    [Fact]
    public async Task Move_WhenARequestIsRepeatedAfterwards_GivesTheFirstAnswerAgain()
    {
        var cart = await OpenCartAsync(Sold);
        await CheckoutHelper.AddItemAsync(Admin, cart, Sold.SlotId, Sold.TicketTypeId, 1, Token);
        var path = $"/api/v1/carts/{cart}/checkout";
        using var first = await PostAsync(path, new { }, key: "once-" + cart);
        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        await MoveAsync(to: 1);

        using var second = await PostAsync(path, new { }, key: "once-" + cart);
        second.StatusCode.ShouldBe(first.StatusCode);
        JsonNode.DeepEquals(
            JsonNode.Parse(await second.Content.ReadAsStringAsync(Token)),
            JsonNode.Parse(await first.Content.ReadAsStringAsync(Token))).ShouldBeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Move_WhileAnOrderForTwoEventsIsHalfDone_TheOrderIsStillCompleted(int target)
    {
        var bought = 0;

        for (var point = 4; point <= 44; point += 4)
        {
            // Every second time the event starts on the target and moves back.
            var (from, to) = bought % 2 == 0 ? (2, target) : (target, 2);
            var orderId = await CheckOutBothAsync(quantity: 1);
            var notice = await SettleAsync(Home, orderId);
            Killer.KillAt(point);
            await DeliverAsync(notice);
            Killer.Restart();

            (await MoveAsync(to)).ShouldBe(SliceMoveState.Done, await LastErrorAsync());
            await Task.Delay(ShardDirectory.ConfirmedFor * 2, Token);
            (await DeliverAsync(notice)).ShouldBe(HttpStatusCode.OK);
            await RunWorkerAsync(orderId);
            await RunWorkerAsync(orderId);

            bought++;
            (await OrderAsync(orderId)).Status.ShouldBe(OrderStatus.Confirmed, $"{point}");
            (await TicketsAsync(orderId)).Select(ticket => ticket.SlotId)
                .ShouldBe([Home.SlotId, Away.SlotId], ignoreOrder: true, $"{point}");
            (await PoolAsync(to)).ShouldBe((0, bought), $"{point}");
            (await StockAsync(Home)).ShouldBe((0, bought), $"{point}");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Move_WhileAnExchangeIsHalfDone_LeavesExactlyOneTicketForEachSold(int target)
    {
        var exchanged = 0;
        var bought = 0;

        for (var point = 10; point <= 80; point += 10)
        {
            var order = await BuyAsync(Home, quantity: 1);
            var ticket = (await TicketsAsync(order.Id)).Single();
            bought++;

            Killer.KillAt(point);

            try
            {
                using var response = await PostAsync(
                    $"/api/v1/orders/{order.Id}/exchanges",
                    new ExchangeRequest([ticket.Id], Away.SlotId, Away.TicketTypeId, "another event"));
            }
            catch (HttpRequestException)
            {
                // Stopped while it was answering.
            }

            Killer.Restart();

            (await MoveAsync(target)).ShouldBe(SliceMoveState.Done, await LastErrorAsync());
            await Task.Delay(ShardDirectory.ConfirmedFor * 2, Token);
            await RunWorkerAsync(order.Id);
            await RunWorkerAsync(order.Id);

            // Stopped early, nothing was exchanged. Later it is finished. Never both, never neither.
            var live = (await TicketsAsync(order.Id)).Single(t => t.Status == TicketStatus.Issued);
            exchanged += live.SlotId == Away.SlotId ? 1 : 0;
            (await PoolAsync(target)).Sold.ShouldBe(exchanged, $"{point}");
            (await StockAsync(Home)).Sold.ShouldBe(bought - exchanged, $"{point}");

            // Back, because this is about exchanges that begin between two databases.
            (await MoveAsync(to: 2)).ShouldBe(SliceMoveState.Done, await LastErrorAsync());
            await Task.Delay(ShardDirectory.ConfirmedFor * 2, Token);
        }

        exchanged.ShouldBeInRange(1, bought - 1);
    }

    [Fact]
    public async Task Move_WhenTheProcessStopsAtAnyStep_IsFinishedOrUndoneByTheNextOne()
    {
        var order = await BuyAsync(Sold, quantity: 2);
        var (from, to) = (2, 1);

        foreach (var step in Enum.GetValues<SliceMoveStep>())
        {
            var before = await FingerprintAsync(from);
            var id = await RequestAsync(to);
            await Should.ThrowAsync<SliceMoveKilledException>(
                () => CreateMover(reached => reached == step).RunAsync(id, Token), step.ToString());

            (await SellersAsync()).ShouldBeLessThanOrEqualTo(1, step.ToString());

            // Finishes it, or starts again -- and "starts again" is a real answer, not a failure: a run
            // whose pause overruns undoes the move and asks for another attempt (ADR 0024), which is
            // what a loaded machine produces and what the operator's loop then does. So this retries
            // rather than demanding that the very next run succeed; what is being asserted below is
            // the invariant, that the slice is never half-moved and never has two sellers.
            var outcome = SliceMoveState.Requested;
            for (var attempt = 1; attempt <= 5 && outcome != SliceMoveState.Done; attempt++)
            {
                outcome = await CreateMover().RunAsync(id, Token);
            }

            outcome.ShouldBe(SliceMoveState.Done, $"{step}: {await LastErrorAsync()}");
            (await SellersAsync()).ShouldBe(1, step.ToString());
            (await FingerprintAsync(to)).ShouldBe(before, step.ToString());

            // Bought on the new shard, so that the next move has something the old copy there has not.
            await Task.Delay(ShardDirectory.ConfirmedFor * 2, Token);
            await BuyAsync(Sold with { Shard = to }, quantity: 1);
            (from, to) = (to, from);
        }

        (await OrderAsync(order.Id)).Lines.Single().Quantity.ShouldBe(2);
        (await PoolAsync(from)).ShouldBe((0, 2 + Enum.GetValues<SliceMoveStep>().Length));
    }

    [Fact]
    public async Task Move_ThereAndBackWhileManyBuy_LosesNoOrderAndSellsNothingTwice()
    {
        await using (var context = On(2))
        {
            await context.InventoryPools.Where(p => p.SlotId == Sold.SlotId).ExecuteUpdateAsync(
                set => set.SetProperty(p => p.Capacity, 100_000), Token);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var bought = new ConcurrentBag<Guid>();
        var buyers = Enumerable.Range(0, 6).Select(_ => Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    bought.Add(await BuyWithRetriesAsync());
                }
            },
            Token)).ToArray();

        foreach (var target in new[] { 1, 2, 1 })
        {
            var sofar = bought.Count;
            (await MoveAsync(target)).ShouldBe(SliceMoveState.Done, await LastErrorAsync());
            await WaitUntilAsync(() => bought.Count > sofar + 5 || buyers.Any(buyer => buyer.IsCompleted));
        }

        await stop.CancelAsync();
        await Task.WhenAll(buyers);

        await using var now = On(1);
        var orders = await now.Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.Confirmed).Select(o => o.Id).ToListAsync(Token);
        orders.ShouldBe(bought, ignoreOrder: true);
        (await now.Tickets.CountAsync(Token)).ShouldBe(bought.Count);
        (await PoolAsync(1)).ShouldBe((0, bought.Count));

        await using var control = new SqlConnection(Shards[0]);
        (await control.QueryAsync<int>(
            "SELECT PausedMilliseconds FROM SliceMoves WHERE SliceId = @Slice;", new { Slice }))
            .ShouldAllBe(paused => paused < 6_000);
    }

    [Fact]
    public async Task Move_WhileALastSaleIsStillRunning_WaitsForItAndTakesItAlong()
    {
        var id = await RequestAsync(to: 1);
        await using var last = new SqlConnection(Shards[2]);
        await last.OpenAsync(Token);
        await using var sale = (SqlTransaction)await last.BeginTransactionAsync(Token);
        var commit = Task.CompletedTask;

        (await CreateMover(step =>
        {
            if (step == SliceMoveStep.Closed)
            {
                last.Execute(
                    $"""
                    {SliceGuard.Require}
                    UPDATE InventoryPools SET Held = Held + 1 WHERE SlotId = @SlotId;
                    """,
                    new { Slice, Sold.SlotId },
                    sale);

                // Long after the last copy before the freeze.
                commit = Task.Delay(1_500, Token).ContinueWith(_ => sale.Commit(), TaskScheduler.Default);
            }

            return false;
        }).RunAsync(id, Token)).ShouldBe(SliceMoveState.Done, await LastErrorAsync());

        await commit;
        (await PoolAsync(1)).ShouldBe((1, 0));
    }

    [Fact]
    public async Task Move_WhenTheFreezeTakesTooLong_IsUndoneAndSucceedsLater()
    {
        _options.LongestPauseMilliseconds = 1_500;
        var id = await RequestAsync(to: 1);

        await using (var busy = new SqlConnection(Shards[2]))
        {
            // A sale that hangs: the slice cannot freeze before it ends.
            await busy.OpenAsync(Token);
            await using var sale = (SqlTransaction)await busy.BeginTransactionAsync(Token);
            var begun = false;
            var hanging = Task.CompletedTask;

            var state = await CreateMover(step =>
            {
                if (step == SliceMoveStep.Closed && !begun)
                {
                    begun = true;
                    hanging = Task.Delay(3_000, Token).ContinueWith(_ => sale.Rollback(), TaskScheduler.Default);
                    busy.Execute($"DECLARE @Slice int = {Slice}; {SliceGuard.Require}", transaction: sale);
                }

                return false;
            }).RunAsync(id, Token);

            begun.ShouldBeTrue();
            await hanging;
            state.ShouldBe(SliceMoveState.Requested);
            (await OwnershipAsync(2)).State.ShouldBe("Owned");
        }

        await BuyAsync(Sold, quantity: 1);
        (await CreateMover().ListDueAsync(Token)).ShouldContain(id);
        (await CreateMover().RunAsync(id, Token)).ShouldBe(SliceMoveState.Done);
        (await PoolAsync(1)).ShouldBe((0, 1));
    }

    [Theory]
    [InlineData("UPDATE InventoryPools SET Sold = Sold - 1 WHERE SlotId = @SlotId;")]
    [InlineData("DELETE FROM Tickets WHERE SlotId = @SlotId;")]
    [InlineData("UPDATE l SET Quantity = 9 FROM OrderLines l WHERE l.SlotId = @SlotId;")]
    public async Task Move_WhenTheCopiesDiffer_IsCancelledAndTheOldShardGoesOnSelling(string damage)
    {
        _options.MaxAttempts = 1;
        await BuyAsync(Sold, quantity: 1);
        var id = await RequestAsync(to: 1);

        // Before the comparison that runs while the slice still sells, which is what finds it. Damage done
        // after that comparison, to a row that then never changes, is no longer noticed (ADR 0024).
        var state = await CreateMover(step =>
        {
            if (step == SliceMoveStep.Copied)
            {
                using var there = new SqlConnection(Shards[1]);
                there.Execute(
                    $"""
                    BEGIN TRANSACTION;
                    UPDATE SliceOwnership SET State = N'Owned' WHERE SliceId = {Slice};
                    {damage}
                    UPDATE SliceOwnership SET State = N'Arriving' WHERE SliceId = {Slice};
                    COMMIT;
                    """,
                    new { Sold.SlotId });
            }

            return false;
        }).RunAsync(id, Token);

        state.ShouldBe(SliceMoveState.Cancelled);
        (await LastErrorAsync()).ShouldNotBeNull().ShouldContain("differ");
        (await OwnershipAsync(1)).ShouldBe((null, 0), "what was copied is deleted");
        await BuyAsync(Sold, quantity: 1);
        (await PoolAsync(2)).ShouldBe((0, 2));
    }

    [Fact]
    public async Task Move_WhenARowChangesAfterTheCopiesWereCompared_CopiesItAndComparesItAgain()
    {
        await BuyAsync(Sold, quantity: 1);
        var id = await RequestAsync(to: 1);
        var changed = false;

        await using (var source = new SqlConnection(Shards[2]))
        {
            await source.OpenAsync(Token);

            (await CreateMover(step =>
            {
                // Between the comparison that narrows the pause and the freeze. The pause compares only what
                // was copied after that comparison, so this change has to be on that list on both shards: if
                // it were copied and not listed, or listed and not copied, the counts would not match.
                if (step == SliceMoveStep.Verified && !changed)
                {
                    changed = true;
                    source.Execute(
                        $"""
                        {SliceGuard.Require}
                        UPDATE InventoryPools SET Held = Held + 5 WHERE SlotId = @SlotId;
                        """,
                        new { Slice, Sold.SlotId });
                }

                return false;
            }).RunAsync(id, Token)).ShouldBe(SliceMoveState.Done, await LastErrorAsync());
        }

        changed.ShouldBeTrue();
        (await PoolAsync(1)).ShouldBe((5, 1));
    }

    [Fact]
    public async Task Move_WhileAnotherUsesTheShard_Waits()
    {
        var id = await RequestAsync(to: 1);
        await using var other = new SqlConnection(Shards[0]);
        await other.OpenAsync(Token);
        await other.ExecuteAsync(
            "EXEC sp_getapplock 'ticketing-slice-move:two', 'Exclusive', 'Session', 0;");

        (await CreateMover().RunAsync(id, Token)).ShouldBe(SliceMoveState.Requested);
        (await OwnershipAsync(2)).ShouldBe(("Owned", 1));

        await other.ExecuteAsync("EXEC sp_releaseapplock 'ticketing-slice-move:two', 'Session';");
        (await CreateMover().RunAsync(id, Token)).ShouldBe(SliceMoveState.Done);
    }

    [Fact]
    public async Task Request_ForASliceThatIsThereOrOnItsWay_IsIgnored()
    {
        (await CreateMover().RequestAsync(Slice, Names[2], "test", Token)).ShouldBeNull();
        await RequestAsync(to: 1);
        (await CreateMover().RequestAsync(Slice, Names[0], "test", Token)).ShouldBeNull();
        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => CreateMover().RequestAsync(RoutedId.First, Names[1], "test", Token));
    }

    [Fact]
    public async Task ReportingCopy_AfterAMove_HasWhatWasSoldOnBothShards()
    {
        await Factory.CopyToReportingAsync(Token);
        var copied = await BuyAsync(Sold, quantity: 1);
        await Factory.CopyToReportingAsync(Token);
        var lateId = await BuyAsync(Sold, quantity: 1);

        // Only the target is copied, while the rows are there but hidden. That must not count as having seen
        // them, or the second order never shows up.
        var id = await RequestAsync(to: 1);
        (await CreateMover(step =>
        {
            if (step == SliceMoveStep.Copied)
            {
                CopyTarget();
                using var there = new SqlConnection(Shards[1]);
                there.Execute("UPDATE Venues SET Name = Name;");
                CopyTarget();
            }

            return false;
        }).RunAsync(id, Token)).ShouldBe(SliceMoveState.Done, await LastErrorAsync());

        var newest = await BuyAsync(Sold with { Shard = 1 }, quantity: 1);

        using (var refund = await PostAsync(
            $"/api/v1/orders/{copied.Id}/refunds", new RefundRequest([(await TicketsAsync(copied.Id)).Single().Id], "after the move")))
        {
            refund.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        await Factory.CopyToReportingAsync(Token);

        var orders = await PageAllAsync<OrderResponse>("/api/v1/orders");
        orders.Select(o => o.Id).ShouldBe([copied.Id, lateId.Id, newest.Id], ignoreOrder: true);
        orders.Single(o => o.Id == copied.Id).Status.ShouldBe((await OrderAsync(copied.Id)).Status);

        await using var reporting = DatabaseFixture.CreateContext(Tenant, Reporting);
        (await reporting.InventoryPools.SingleAsync(p => p.SlotId == Sold.SlotId, Token)).Sold.ShouldBe(2);

        void CopyTarget()
        {
            using var scope = Factory.Services.GetRequiredService<ShardScopes>().All
                .Single(shard => shard.Name == Names[1]).CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ReportingCopier>()
                .CopyAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    [Fact]
    public async Task DeleteOldCopies_AfterAWeek_DeletesOnlyWhatAnotherShardSells()
    {
        await BuyAsync(Sold, quantity: 2);
        await MoveAsync(to: 1);
        var later = new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(6));

        await CreateMover(time: later).DeleteOldCopiesAsync(Token);
        (await CountHiddenOrdersAsync()).ShouldBe(1);

        // The new shard lost it, for example because an older backup was restored. The copy is all there is.
        later.Advance(TimeSpan.FromDays(2));
        await SetStateAsync(1, "Moved");
        await CreateMover(time: later).DeleteOldCopiesAsync(Token);
        (await CountHiddenOrdersAsync()).ShouldBe(1);

        await SetStateAsync(1, "Owned");
        await CreateMover(time: later).DeleteOldCopiesAsync(Token);
        (await OwnershipAsync(2)).ShouldBe((null, 0));

        await using (var old = On(2))
        {
            // With its row gone nothing is hidden any more.
            (await old.Orders.CountAsync(Token)).ShouldBe(0);
            (await old.Tickets.CountAsync(Token)).ShouldBe(0);
            (await old.OutboxMessages.IgnoreQueryFilters()
                .CountAsync(m => EF.Property<int>(m, SliceMap.Column) == Slice, Token)).ShouldBe(0);
        }

        (await PoolAsync(1)).ShouldBe((0, 2));
        await MoveAsync(to: 2);
        (await PoolAsync(2)).ShouldBe((0, 2));
    }

    [Fact]
    public async Task Move_WhenDone_RecordsOnlyTheChangesThatReportsNeed()
    {
        await MoveAsync(to: 1);

        await using var context = On(2);
        await using var source = new SqlConnection(Shards[2]);
        (await source.QueryAsync<string>("SELECT OBJECT_NAME(object_id) FROM sys.change_tracking_tables;"))
            .ShouldBe(ReportingCopier.ListTrackedTables(context.Model), ignoreOrder: true);
    }

    [Fact]
    public async Task Move_WhileRequestsBeginAndEnd_TakesTheirRecordsAlongWithoutTrackingThem()
    {
        // They are found by their number and state. Tracking them made every order wait (ADR 0027).
        await using var source = new SqlConnection(Shards[2]);
        await source.OpenAsync(Token);
        string[] before = ["finished", "finishes while copying", "finishes at the end", "fails while copying", "stays"];

        foreach (var key in before)
        {
            await AddRecordAsync(source, key, isFinished: key == "finished");
        }

        IEnumerable<string> tracked = [];

        (await CreateMover(step =>
        {
            if (step == SliceMoveStep.Copied)
            {
                tracked = source.Query<string>("SELECT OBJECT_NAME(object_id) FROM sys.change_tracking_tables;");
                Finish("finishes while copying");
                source.Execute("DELETE FROM IdempotencyRecords WHERE [Key] = N'fails while copying';");
                AddRecordAsync(source, "begins while copying", isFinished: false).GetAwaiter().GetResult();
            }

            if (step == SliceMoveStep.Closed)
            {
                Finish("finishes at the end");
                Finish("begins while copying");
                AddRecordAsync(source, "begins at the end", isFinished: true).GetAwaiter().GetResult();
            }

            return false;
        }).RunAsync(await RequestAsync(to: 1), Token)).ShouldBe(SliceMoveState.Done, await LastErrorAsync());

        tracked.ShouldContain("Carts");
        tracked.ShouldNotContain("IdempotencyRecords");
        await using var target = new SqlConnection(Shards[1]);
        (await target.QueryAsync<(string, int)>(
            "SELECT [Key], Status FROM IdempotencyRecords WHERE SliceId = @Slice AND ClientId = N'moving';",
            new { Slice })).ShouldBe(
        [
            ("finished", 2),
            ("finishes while copying", 2),
            ("finishes at the end", 2),
            ("stays", 1),
            ("begins while copying", 2),
            ("begins at the end", 2),
        ],
            ignoreOrder: true);

        void Finish(string key) => source.Execute(
            "UPDATE IdempotencyRecords SET Status = 2, ResponseCode = 200 WHERE [Key] = @key;", new { key });
    }

    private Task<int> AddRecordAsync(SqlConnection connection, string key, bool isFinished) =>
        connection.ExecuteAsync(
            """
            INSERT INTO IdempotencyRecords
                (Id, OrganizationId, ClientId, [Key], RequestHash, Status, ResponseCode, CreatedAt, SliceId)
            VALUES (NEWID(), NEWID(), N'moving', @key, N'hash', @Status, @Code, SYSDATETIMEOFFSET(), @Slice);
            """,
            new { key, Status = isFinished ? 2 : 1, Code = isFinished ? 200 : (int?)null, Slice });

    private SliceMover CreateMover(Func<SliceMoveStep, bool>? isKilledAt = null, TimeProvider? time = null) =>
        new(
            Factory.Services.GetRequiredService<ShardCatalog>(),
            On(0),
            Options.Create(_options),
            time ?? TimeProvider.System,
            NullLogger<SliceMover>.Instance)
        {
            IsKilledAt = isKilledAt,
        };

    private async Task<int> RequestAsync(int to) =>
        (await CreateMover().RequestAsync(Slice, Names[to], "test", Token)).ShouldNotBeNull();

    private async Task<SliceMoveState> MoveAsync(int to) =>
        await CreateMover().RunAsync(await RequestAsync(to), Token);

    private Task<RedemptionResult> ScanAsync(string barcode) =>
        ScanAsync(new RedeemRequest(barcode, null, null, "gate-1", "A"));

    /// <summary>What a buyer's program does: the same request again when told that the event is moving.</summary>
    private async Task<Guid> BuyWithRetriesAsync()
    {
        var cart = await RetryAsync<CartResponse>("/api/v1/carts", new CreateCartRequest(SlotId: Sold.SlotId));
        await RetryAsync<CartResponse>(
            $"/api/v1/carts/{cart.Id}/items", new AddCartItemRequest(Sold.SlotId, Sold.TicketTypeId, 1));
        var order = (await RetryAsync<CheckoutResponse>($"/api/v1/carts/{cart.Id}/checkout", new { })).Order;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await NotifyAsync(await SettleAnywhereAsync(order.Id));

                return order.Id;
            }
            catch (ShouldAssertException) when (attempt < 20)
            {
                // The provider sends a notice again when the answer was not 200.
                await Task.Delay(100, Token);
            }
        }
    }

    private async Task<T> RetryAsync<T>(string path, object body)
    {
        var key = Guid.CreateVersion7().ToString();

        for (var attempt = 1; ; attempt++)
        {
            using var response = await PostAsync(path, body, key);

            if (response.StatusCode != HttpStatusCode.ServiceUnavailable || attempt == 20)
            {
                response.IsSuccessStatusCode.ShouldBeTrue(
                    $"{path}: {await response.Content.ReadAsStringAsync(Token)}");

                return (await response.Content.ReadTicketingJsonAsync<T>(Token))!;
            }

            await Task.Delay(100, Token);
        }
    }

    /// <summary>Pays an order, whichever shard it is on at this moment.</summary>
    private async Task<string> SettleAnywhereAsync(Guid orderId)
    {
        for (var look = 0; look < 200; look++)
        {
            foreach (var shard in new[] { 1, 2 })
            {
                await using var context = On(shard);

                if (await context.Payments.AnyAsync(p => p.OrderId == orderId, Token))
                {
                    return await SettleAsync(Sold with { Shard = shard }, orderId);
                }
            }

            await Task.Delay(50, Token);
        }

        throw new InvalidOperationException($"Order {orderId} is on no shard.");
    }

    private static async Task WaitUntilAsync(Func<bool> isTrue)
    {
        for (var i = 0; i < 600 && !isTrue(); i++)
        {
            await Task.Delay(50, Token);
        }

        isTrue().ShouldBeTrue();
    }

    private async Task<(int Held, int Sold)> PoolAsync(int shard)
    {
        await using var context = On(shard);
        var pool = await context.InventoryPools.AsNoTracking().SingleAsync(p => p.SlotId == Sold.SlotId, Token);

        return (pool.Held, pool.Sold);
    }

    private async Task<(string? State, long Epoch)> OwnershipAsync(int shard)
    {
        await using var connection = new SqlConnection(Shards[shard]);

        return await connection.QuerySingleOrDefaultAsync<(string?, long)>(
            "SELECT State, Epoch FROM SliceOwnership WHERE SliceId = @Slice;", new { Slice });
    }

    /// <summary>How many shards would sell the event.</summary>
    private async Task<int> SellersAsync()
    {
        var states = await Task.WhenAll(Enumerable.Range(0, Shards.Length).Select(OwnershipAsync));

        return states.Count(state => state.State is "Owned" or "Closing");
    }

    private async Task SetStateAsync(int shard, string state)
    {
        await using var connection = new SqlConnection(Shards[shard]);
        await connection.ExecuteAsync(
            "UPDATE SliceOwnership SET State = @state WHERE SliceId = @Slice;", new { state, Slice });
    }

    private async Task<string?> LastErrorAsync()
    {
        await using var control = new SqlConnection(Shards[0]);

        return await control.ExecuteScalarAsync<string?>(
            "SELECT TOP (1) LastError FROM SliceMoves WHERE SliceId = @Slice ORDER BY Id DESC;", new { Slice });
    }

    private async Task<int> CountHiddenOrdersAsync()
    {
        await using var connection = new SqlConnection(Shards[2]);

        return await connection.ExecuteScalarAsync<int>(
            """
            BEGIN TRANSACTION;
            UPDATE SliceOwnership SET State = N'Owned' WHERE SliceId = @Slice;
            SELECT COUNT(*) FROM Orders WHERE dbo.SliceOf(Id) = @Slice;
            ROLLBACK;
            """,
            new { Slice });
    }

    /// <summary>Every value of every row that moves, as one number for each table.</summary>
    private async Task<string> FingerprintAsync(int shard)
    {
        await using var context = On(shard);
        await using var connection = new SqlConnection(Shards[shard]);

        return string.Join('\n', await connection.QueryAsync<string>(
            string.Join(" UNION ALL ", SliceTable.ListAll(context.Model).Select(table => $"""
                SELECT CONCAT('{table.Table.Name} ', COUNT(*), ' ',
                              CHECKSUM_AGG(BINARY_CHECKSUM({CopiedTable.List(table.Table.Columns, "t")})))
                FROM   [{table.Table.Name}] t WHERE {table.SliceOf} = @Slice
                """)) + ";",
            new { Slice }));
    }
}
