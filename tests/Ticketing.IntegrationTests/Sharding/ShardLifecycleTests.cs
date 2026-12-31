using System.Collections.Concurrent;
using System.Net;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Ticketing.Application.Orders;
using Ticketing.Application.Sharding;
using Ticketing.Contracts;
using Ticketing.Domain.Common;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>A database is added, filled, emptied, backed up and deleted while the API runs (ADR 0025).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ShardLifecycleTests(DatabaseFixture fixture) : SplitOrderTestBase(fixture)
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private ShardCatalog Catalog => Factory.Services.GetRequiredService<ShardCatalog>();

    /// <inheritdoc />
    protected override async Task PrepareAsync()
    {
        // Shards that another test left behind would get this test's events.
        await using var control = new SqlConnection(Shards[0]);
        await control.ExecuteAsync("UPDATE Shards SET State = N'Removed' WHERE IsConfigured = 0;");

        Factory.ConfigurationOverrides["ShardPool:ConnectionPattern"] =
            new SqlConnectionStringBuilder(Shards[0]) { InitialCatalog = "Ticketing_{name}" }.ConnectionString;
    }

    [Fact]
    public async Task Shard_FromNewToRemoved_SellsAndLosesNothing()
    {
        await ListConfiguredAsync();
        var name = await RunAsync(shards => shards.AddAsync(Token));
        Catalog.All.ShouldNotContain(shard => shard.Name == name);

        (await RunAsync(shards => shards.ProvisionAsync(name, Token))).ShouldBeTrue();
        (await StateAsync(name)).ShouldBe(ShardState.Ready);
        Catalog.All.ShouldContain(shard => shard.Name == name);

        // Known everywhere, but without events until it had time to become known everywhere.
        (await PlaceAsync()).ShouldNotBe(name);
        (await RunAsync(shards => shards.ActivateAsync(name, Token))).ShouldBeFalse();
        _clock.Advance(ShardLifecycle.KnownAfter);
        (await RunAsync(shards => shards.ActivateAsync(name, Token))).ShouldBeTrue();

        // It has the fewest, so it gets the next one.
        var pool = Shards.Length;
        Shards = [.. Shards, Catalog.Get(name).ConnectionString];
        var sold = await CreateEventAsync("On the new shard");
        sold.Shard.ShouldBe(pool);
        var order = await BuyAsync(sold, quantity: 2);

        await Factory.CopyToReportingAsync(Token);
        (await PageAllAsync<OrderResponse>("/api/v1/orders")).ShouldContain(o => o.Id == order.Id);

        // Emptied: no new events, and the old one goes on selling elsewhere.
        (await RunAsync(shards => shards.DrainAsync(name, Token))).ShouldBeTrue();
        (await PlaceAsync()).ShouldNotBe(name);
        var left = await RunAsync(shards => shards.ContinueDrainAsync(name, Token));
        left.ShouldBe([RoutedId.SliceOf(sold.ProductId)]);
        (await StateAsync(name)).ShouldBe(ShardState.Draining);

        await MoveAwayAsync(left.Single());

        (await RunAsync(shards => shards.ContinueDrainAsync(name, Token))).ShouldBeEmpty();
        (await StateAsync(name)).ShouldBe(ShardState.Empty);
        (await TicketsAsync(order.Id)).Count.ShouldBe(2);

        // The copy that the move left is kept for a week.
        (await RunAsync(shards => shards.ArchiveAsync(name, Token))).ShouldNotBeEmpty();
        (await StateAsync(name)).ShouldBe(ShardState.Empty);
        _clock.Advance(TimeSpan.FromDays(8));
        await CreateMover().DeleteOldCopiesAsync(Token);

        // Then its messages have to be sent, and the reports have to have its last changes.
        await using (var shard = new SqlConnection(Shards[pool]))
        {
            await shard.ExecuteAsync("UPDATE OutboxMessages SET DispatchedAt = SYSDATETIMEOFFSET();");
        }

        (await RunAsync(shards => shards.ArchiveAsync(name, Token)))
            .ShouldHaveSingleItem().ShouldContain("reporting");
        await using (var reporting = new SqlConnection(Reporting))
        {
            await reporting.ExecuteAsync(
                "UPDATE ReportingCopies SET CopiedAt = @At WHERE ShardName = @Name;",
                new { At = _clock.GetUtcNow(), Name = name });
        }

        (await RunAsync(shards => shards.ArchiveAsync(name, Token))).ShouldBeEmpty();
        var archived = await FindAsync(name);
        archived.State.ShouldBe(ShardState.Archived);
        archived.BackupPath.ShouldNotBeNull();
        Catalog.All.ShouldNotContain(shard => shard.Name == name);

        // Nobody has allowed it, so nothing deletes it.
        (await RunAsync(shards => shards.RemoveAsync(name, Token))).ShouldBeFalse();
        (await ExistsAsync(name)).ShouldBeTrue();
        (await RunAsync(shards => shards.ApproveRemovalAsync(name, "the tester", Token))).ShouldBeTrue();
        (await RunAsync(shards => shards.RemoveAsync(name, Token))).ShouldBeTrue();
        (await ExistsAsync(name)).ShouldBeFalse();
        (await StateAsync(name)).ShouldBe(ShardState.Removed);

        // Everything that was sold there is still there to look up and to refund.
        (await OrderAsync(order.Id)).Total.ShouldBe(order.Total);
        using var refund = await RefundAsync(order.Id, [.. (await TicketsAsync(order.Id)).Select(t => t.Id)]);
        refund.StatusCode.ShouldBe(HttpStatusCode.Created);

        // And its name is never used again.
        (await RunAsync(shards => shards.AddAsync(Token))).ShouldNotBe(name);
    }

    [Fact]
    public async Task Archive_WithARowOfAnEventLeft_KeepsTheShard()
    {
        var name = await AddReadyAsync();
        await using (var shard = new SqlConnection(Catalog.Get(name).ConnectionString))
        {
            await shard.ExecuteAsync(
                """
                INSERT INTO InboxMessages (Id, Provider, EventId, EventType, Payload, ReceivedAt, SliceId)
                VALUES (NEWID(), N'test', N'left behind', N'test', N'{}', SYSDATETIMEOFFSET(), 5);
                """);
        }

        await SetStateAsync(name, ShardState.Empty);

        (await RunAsync(shards => shards.ArchiveAsync(name, Token)))
            .ShouldContain(reason => reason.Contains("InboxMessages"));
        (await StateAsync(name)).ShouldBe(ShardState.Empty);
        (await FindAsync(name)).Note.ShouldNotBeNull().ShouldContain("InboxMessages");
    }

    [Fact]
    public async Task Provision_StoppedHalfway_IsFinishedByTheNextAttempt()
    {
        var name = await RunAsync(shards => shards.AddAsync(Token));
        await Factory.Services.GetRequiredService<IShardServers>().CreateAsync(Catalog.Describe(name), Token);

        (await RunAsync(shards => shards.ProvisionAsync(name, Token))).ShouldBeTrue();
        (await RunAsync(shards => shards.ProvisionAsync(name, Token))).ShouldBeFalse();
        (await StateAsync(name)).ShouldBe(ShardState.Ready);
    }

    [Fact]
    public async Task Provision_WithASellerLogin_CreatesOneThatCanSellAndNoMore()
    {
        var seller = new SqlConnectionStringBuilder(Shards[0])
        {
            InitialCatalog = "Ticketing_{name}",
            UserID = "pool_seller",
            Password = "It's-a-Str0ng;one]" + Guid.NewGuid().ToString("N"),
        }.ConnectionString;
        var name = await RunAsync(shards => shards.AddAsync(Token));

        (await RunAsync(shards => shards.ProvisionAsync(name, Token), seller)).ShouldBeTrue();

        await using var connection = new SqlConnection(
            seller.Replace("{name}", name, StringComparison.Ordinal));
        (await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Venues;")).ShouldBeGreaterThan(0);
        await connection.ExecuteAsync(
            "UPDATE Orders SET Status = Status; DELETE FROM InboxMessages; SELECT * FROM dbo.IsSliceHere(1);");
        await connection.ExecuteScalarAsync<long?>(
            "SELECT COUNT_BIG(*) FROM CHANGETABLE(CHANGES dbo.Orders, 0) c;");

        foreach (var forbidden in new[]
        {
            "ALTER TABLE Orders ADD Extra int;",
            "ALTER SECURITY POLICY dbo.SlicesHere WITH (STATE = OFF);",
            "CREATE TABLE Extra (Id int);",
            "CREATE DATABASE Extra;",
        })
        {
            await Should.ThrowAsync<SqlException>(() => connection.ExecuteAsync(forbidden), forbidden);
        }
    }

    [Fact]
    public async Task Request_ForAnEventOnAShardNobodyMentioned_FindsIt()
    {
        var name = await AddReadyAsync();
        await SetStateAsync(name, ShardState.Active);

        // Another API copy, started before the shard was added, that has not looked at the list since.
        var late = new ShardCatalog(Factory.Services.GetRequiredService<IConfiguration>());
        late.All.Count.ShouldBe(3);
        var (slice, shard) = await Factory.Services.GetRequiredService<ShardDirectory>().PlaceAsync(Token);
        shard.Name.ShouldBe(name);

        (await new ShardDirectory(late, TimeProvider.System).FindOwnerAsync(slice, Token))
            .ShouldNotBeNull().Name.ShouldBe(name);
    }

    [Fact]
    public async Task Move_ToAShardThatIsBeingEmptied_IsNotRequested()
    {
        await ListConfiguredAsync();
        await SetStateAsync("two", ShardState.Draining);

        try
        {
            (await CreateMover().RequestAsync(RoutedId.SliceOf(Away.ProductId), "two", "test", Token))
                .ShouldBeNull();
        }
        finally
        {
            await SetStateAsync("two", ShardState.Active);
        }
    }

    [Fact]
    public async Task Resume_WhileBeingEmptied_TakesEventsAgain()
    {
        var name = await AddReadyAsync();
        await SetStateAsync(name, ShardState.Active);
        await RunAsync(shards => shards.DrainAsync(name, Token));
        (await PlaceAsync()).ShouldNotBe(name);

        (await RunAsync(shards => shards.ResumeAsync(name, Token))).ShouldBeTrue();

        (await PlaceAsync()).ShouldBe(name);
        await Should.ThrowAsync<ArgumentException>(
            () => RunAsync(shards => shards.DrainAsync(ShardCatalog.ControlName, Token)));
    }

    [Fact]
    public async Task RunLoops_WhenShardsComeAndGo_StartsAndStopsTheirLoops()
    {
        var running = new ConcurrentDictionary<string, TaskCompletionSource>();
        var started = new ConcurrentDictionary<string, TaskCompletionSource>();
        TaskCompletionSource Signal(
            ConcurrentDictionary<string, TaskCompletionSource> of, string shard) =>
            of.GetOrAdd(shard, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loops = Factory.Services.GetRequiredService<ShardScopes>().RunLoopsAsync(
            async (shard, cancellationToken) =>
            {
                Signal(started, shard.Name).TrySetResult();

                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                finally
                {
                    Signal(running, shard.Name).TrySetResult();
                }
            },
            stop.Token);

        await Signal(started, "three").Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        var name = await AddReadyAsync();
        await Signal(started, name).Task.WaitAsync(TimeSpan.FromSeconds(30), Token);

        await SetStateAsync(name, ShardState.Archived);
        await Signal(running, name).Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Signal(running, "three").Task.IsCompleted.ShouldBeFalse();

        await stop.CancelAsync();
        await loops.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Signal(running, "three").Task.IsCompleted.ShouldBeTrue();
    }

    private async Task<string> AddReadyAsync()
    {
        await ListConfiguredAsync();
        var name = await RunAsync(shards => shards.AddAsync(Token));
        (await RunAsync(shards => shards.ProvisionAsync(name, Token))).ShouldBeTrue();

        return name;
    }

    private Task<int> ListConfiguredAsync() => RunAsync(async shards =>
    {
        await shards.ListConfiguredAsync(Token);

        return 0;
    });

    private async Task<T> RunAsync<T>(Func<ShardLifecycle, Task<T>> work, string? sellerPattern = null)
    {
        await using var context = On(0);

        return await work(new ShardLifecycle(
            Catalog,
            Factory.Services.GetRequiredService<IShardServers>(),
            CreateMover(),
            context,
            Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ShardPoolOptions { SellerPattern = sellerPattern }),
            _clock,
            NullLogger<ShardLifecycle>.Instance));
    }

    private SliceMover CreateMover() => new(
        Catalog,
        On(0),
        Options.Create(new SliceMoverOptions { GraceMilliseconds = 300, RetryAfterSeconds = 0 }),
        _clock,
        NullLogger<SliceMover>.Instance);

    private async Task MoveAwayAsync(int slice)
    {
        var move = (await RunAsync(shards => shards.MoveAwayAsync(slice, "test", Token))).ShouldNotBeNull();
        (await CreateMover().RunAsync(move, Token)).ShouldBe(SliceMoveState.Done);
    }

    private async Task<string> PlaceAsync() =>
        (await Factory.Services.GetRequiredService<ShardDirectory>().PlaceAsync(Token)).Shard.Name;

    private async Task<ShardStatus> FindAsync(string name) =>
        (await RunAsync(shards => shards.ListAsync(Token))).Single(shard => shard.Name == name);

    private async Task<ShardState> StateAsync(string name) => (await FindAsync(name)).State;

    private async Task SetStateAsync(string name, ShardState state)
    {
        await using var control = new SqlConnection(Shards[0]);
        await control.ExecuteAsync(
            "UPDATE Shards SET State = @State WHERE Name = @Name;",
            new { Name = name, State = state.ToString() });
        await Catalog.RefreshAsync(Token);
    }

    private async Task<bool> ExistsAsync(string name)
    {
        await using var control = new SqlConnection(Shards[0]);

        return await control.ExecuteScalarAsync<int?>(
            "SELECT DB_ID(@Database);", new { Database = $"Ticketing_{name}" }) is not null;
    }
}
