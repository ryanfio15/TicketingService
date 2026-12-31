using System.Net;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Common;
using Ticketing.Application.Orders;
using Ticketing.Application.Reporting;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Infrastructure.Reporting;
using Ticketing.Infrastructure.Sharding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>Lists and reports read from a database that every shard is copied to (ADR 0021).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ReportingDatabaseTests(DatabaseFixture fixture) : SplitOrderTestBase(fixture)
{
    [Fact]
    public async Task ListOrders_AfterACopy_ShowsEachOrderAsItIsWithItsPayment()
    {
        var orderId = await CheckOutAsync(Home, quantity: 1);
        await CopyAsync();

        var listed = (await ListOrdersAsync()).ShouldHaveSingleItem();
        listed.Id.ShouldBe(orderId);
        listed.Status.ShouldBe(OrderStatus.PendingPayment);
        listed.Payment!.Status.ShouldBe(PaymentStatus.Pending);

        await NotifyAsync(await SettleAsync(Home, orderId));
        await CopyAsync();

        listed = (await ListOrdersAsync()).ShouldHaveSingleItem();
        listed.Status.ShouldBe(OrderStatus.Confirmed);
        listed.Payment!.Status.ShouldBe(PaymentStatus.Succeeded);
        listed.Lines.ShouldHaveSingleItem().SlotId.ShouldBe(Home.SlotId);
    }

    [Fact]
    public async Task ListOrders_AfterAnExchangeAtTheSamePrice_ShowsTheNewLine()
    {
        var order = await BuyAsync(Home, quantity: 1);
        await CopyAsync();

        // Copied twice, so the pass that follows looks only at what the exchange changed.
        await CopyAsync();

        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(31);
        await SendAsync<CreateSlotsResponse>(
            HttpMethod.Post,
            $"/api/v1/products/{Home.ProductId}/slots",
            new CreateSlotsRequest(day, day, new TimeOnly(12, 0), new TimeOnly(12, 0), 60, 60, null, null, 0));
        var slots = await Admin.GetTicketingJsonAsync<Page<SlotResponse>>(
            $"/api/v1/products/{Home.ProductId}/slots", Token);
        var later = slots!.Items.Single(slot => slot.Id != Home.SlotId).Id;
        var ticket = (await TicketsAsync(order.Id)).Single();

        using var response = await PostAsync(
            $"/api/v1/orders/{order.Id}/exchanges",
            new ExchangeRequest([ticket.Id], later, Home.TicketTypeId, "another day"));
        response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync(Token));
        await CopyAsync();

        (await ListOrdersAsync()).Single().Lines.Select(line => line.SlotId)
            .ShouldBe([Home.SlotId, later], ignoreOrder: true);
    }

    [Fact]
    public async Task Reports_ForAnOrderAcrossTwoDatabases_CountBothEvents()
    {
        var orderId = await BuyBothAsync(quantity: 3);
        var tickets = await TicketsAsync(orderId);

        using (var refunded = await RefundAsync(
            orderId, [tickets.First(t => t.SlotId == Away.SlotId).Id]))
        {
            refunded.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        var voided = tickets.Last(t => t.SlotId == Away.SlotId).Id;

        using (var response = await PostAsync(
            $"/api/v1/tickets/{voided}/void", new VoidTicketRequest(VoidReasonCode.IssuedInError, null)))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
        }

        var before = DateTimeOffset.UtcNow;
        await CopyAsync();
        await RebuildAsync();

        var sales = await ReportAsync<SalesReportRow>("sales", "&groupBy=Slot");
        sales.Rows.Count.ShouldBe(2);
        sales.ComputedAt.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(before);

        var home = sales.Rows.Single(row => row.SlotId == Home.SlotId);
        (home.Units, home.Net, home.Refunded, home.VoidedUnits).ShouldBe((3, 75m, 0m, 0));
        var away = sales.Rows.Single(row => row.SlotId == Away.SlotId);
        (away.Units, away.Net, away.Refunded, away.VoidedUnits).ShouldBe((3, 75m, 25m, 1));

        var refunds = await ReportAsync<RefundReportRow>("refunds");
        refunds.ComputedAt.ShouldNotBeNull();
        refunds.Rows.Count.ShouldBe(2);
        refunds.Rows.ShouldAllBe(row => row.OrderId == orderId && row.Actor != null);

        var stock = await ReportAsync<InventoryUtilizationRow>("inventory-utilization");
        stock.Rows.Count.ShouldBe(3);
        stock.Rows.ShouldAllBe(row => row.Sold == row.LiveTickets);
        stock.Rows.Single(row => row.SlotId == Home.SlotId).Sold.ShouldBe(3);
        stock.Rows.Single(row => row.SlotId == Away.SlotId).Sold.ShouldBe(1);
    }

    [Fact]
    public async Task Copy_WhenAShardWasNeverCopied_ReportsAre503UntilItIs()
    {
        var order = await BuyAsync(Home, quantity: 1);
        await CopyAsync();

        // As if the first copy had stopped before its end: the rows are there, the note that it is done is not.
        await ExecuteAsync("DELETE FROM ReportingCopies WHERE ShardName = 'two';");

        foreach (var path in new[]
        {
            "orders", "reports/reconciliation", "reports/tax-review", Range("reports/sales"),
            Range("reports/refunds"), Range("reports/redemptions"), Range("reports/inventory-utilization"),
            Range("reports/partner-statements"),
        })
        {
            using var response = await Admin.GetAsync(new Uri($"/api/v1/{path}", UriKind.Relative), Token);
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, path);
        }

        await CopyAsync();

        (await ListOrdersAsync()).ShouldHaveSingleItem().Id.ShouldBe(order.Id);
    }

    [Theory]
    [InlineData("Version = -1, PreviousVersion = -1")]
    [InlineData("Version = 1000000000, PreviousVersion = 1000000000")]
    public async Task Copy_WhenItCannotContinueWhereItWas_CopiesEverythingAgain(string progress)
    {
        var order = await BuyAsync(Home, quantity: 1);
        await CopyAsync();
        await CopyAsync();

        await ExecuteAsync($"""
            DELETE FROM OrderLines WHERE OrderId = '{order.Id}';
            DELETE FROM Orders WHERE Id = '{order.Id}';
            UPDATE ReportingCopies SET {progress};
            """);
        await CopyAsync();

        (await ListOrdersAsync()).ShouldHaveSingleItem().Lines.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Copy_WithNothingNew_LeavesTheRowsAloneAndIsCurrent()
    {
        await BuyBothAsync(quantity: 1);
        await CopyAsync();
        var versions = await ReadRowVersionsAsync();
        var before = DateTimeOffset.UtcNow;

        await CopyAsync();
        await CopyAsync();

        (await ReadRowVersionsAsync()).ShouldBe(versions);
        await using var scope = Factory.Services.CreateAsyncScope();
        var status = await scope.ServiceProvider.GetRequiredService<IReportingStatus>().CheckAsync(Token);
        status.Value.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(before);
    }

    [Fact]
    public async Task Copy_WithTheApplicationsOwnLogin_NeedsOnlyTheDocumentedRights()
    {
        // The rights README and kubernetes/migrate.yaml give it. The other tests connect as administrator.
        const string password = "Only-for-this-t3st-container";
        var databases = Shards.Append(Reporting).ToList();

        foreach (var database in databases)
        {
            await using var admin = new SqlConnection(database);
            await admin.ExecuteAsync(
                $"""
                IF SUSER_ID('copy_app') IS NULL CREATE LOGIN copy_app WITH PASSWORD = '{password}';
                IF USER_ID('copy_app') IS NULL CREATE USER copy_app FOR LOGIN copy_app;
                ALTER ROLE db_datareader ADD MEMBER copy_app;
                ALTER ROLE db_datawriter ADD MEMBER copy_app;
                """
                + (database == Reporting
                    ? string.Empty
                    : "GRANT VIEW CHANGE TRACKING ON SCHEMA::dbo TO copy_app;"));
        }

        var names = new[] { "ConnectionStrings:Ticketing", "Shards:two", "Shards:three", "ConnectionStrings:Reporting" };
        await using var limited = new TicketingApiFactory();

        foreach (var (name, database) in names.Zip(databases))
        {
            limited.ConfigurationOverrides[name] =
                new SqlConnectionStringBuilder(database) { UserID = "copy_app", Password = password }
                    .ConnectionString;
        }

        await CheckOutAsync(Home, quantity: 1);
        await limited.CopyToReportingAsync(Token);

        (await ListOrdersAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Copy_ByTwoWorkersAtOnce_IsDoneByOne()
    {
        await using var other = new SqlConnection(Reporting);
        await other.OpenAsync(Token);
        await other.ExecuteAsync(
            "EXEC sp_getapplock 'ticketing-reporting-copy:two', 'Exclusive', 'Session', 0;");

        await CheckOutAsync(Home, quantity: 1);
        await CopyAsync();
        (await ListOrdersAsync()).ShouldBeEmpty("the other worker is copying this shard");

        await other.ExecuteAsync("EXEC sp_releaseapplock 'ticketing-reporting-copy:two', 'Session';");
        await CopyAsync();
        (await ListOrdersAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Copy_WhileManyBuyersWrite_MissesNothing()
    {
        await CopyAsync();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var copying = Task.Run(
            async () =>
            {
                var passes = 0;

                for (; !stop.IsCancellationRequested; passes++)
                {
                    await CopyAsync();
                }

                return passes;
            },
            Token);

        // Transactions that take different times, so they commit in another order than they started.
        await Task.WhenAll(Enumerable.Range(0, 16).Select(async writer =>
        {
            await using var connection = new SqlConnection(Shards[Home.Shard]);
            await connection.OpenAsync(Token);

            for (var i = 0; i < 500; i++)
            {
                await connection.ExecuteAsync(
                    """
                    BEGIN TRANSACTION;
                    DECLARE @Id uniqueidentifier = NEWID();
                    INSERT INTO Redemptions (Id, OrganizationId, ScannedCode, Result, DeviceId, DryRun, ScannedAt)
                    VALUES (@Id, @OrganizationId, 'x', 'Unknown', @Device, 0, SYSDATETIMEOFFSET());
                    IF @Wait = 1 WAITFOR DELAY '00:00:00.005';
                    UPDATE Redemptions SET Gate = 'done' WHERE Id = @Id;
                    COMMIT TRANSACTION;
                    """,
                    new { Tenant.OrganizationId, Device = $"d{writer}", Wait = (i + writer) % 3 == 0 });
            }
        }));

        await stop.CancelAsync();
        (await copying).ShouldBeGreaterThan(3, "the copy has to run while they write");
        await CopyAsync();

        await using var reporting = new SqlConnection(Reporting);
        (await reporting.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM Redemptions WHERE OrganizationId = @OrganizationId AND Gate = 'done';",
            new { Tenant.OrganizationId })).ShouldBe(8_000);
    }

    [Fact]
    public async Task ListOrders_WhileAShardIsUnreachable_StillAnswersAndSaysHowOldItIs()
    {
        await BuyBothAsync(quantity: 1);
        await CopyAsync();
        await using var cutOff = CreateCutOffFactory();
        using var client = cutOff.CreateClient();
        client.DefaultRequestHeaders.Authorization = Admin.DefaultRequestHeaders.Authorization;

        var page = await client.GetTicketingJsonAsync<Page<OrderResponse>>("/api/v1/orders", Token);
        page!.Items.Count.ShouldBe(1);

        await using (var scope = cutOff.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ShardSession>()
                .Use(cutOff.Services.GetRequiredService<ShardCatalog>().Get("three"));
            var copier = scope.ServiceProvider.GetRequiredService<ReportingCopier>();
            await Should.ThrowAsync<SqlException>(() => copier.CopyAsync(Token));
            copier.ReadLag().ShouldBeGreaterThan(TimeSpan.Zero);
        }
    }

    [Theory]
    [InlineData(null, "is not configured")]
    [InlineData("Server=a;Database=Two", "also sells")]
    public void ShardCatalog_WithoutAReportingDatabaseOfItsOwn_Throws(string? reporting, string because)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Ticketing"] = "Server=a;Database=One",
                ["Shards:two"] = "Server=a;Database=Two",
                ["ConnectionStrings:Reporting"] = reporting,
            })
            .Build();

        Should.Throw<InvalidOperationException>(() => new ShardCatalog(configuration).All)
            .Message.ShouldContain(because);
    }

    private Task CopyAsync() => Factory.CopyToReportingAsync(Token);

    private async Task RebuildAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IReportingRepository>()
            .RebuildSalesRollupsAsync(
                Tenant.OrganizationId, today.AddDays(-1), today.AddDays(1), DateTimeOffset.UtcNow, Token);
    }

    private Task<List<OrderResponse>> ListOrdersAsync() => PageAllAsync<OrderResponse>("/api/v1/orders");

    private async Task<ReportResponse<T>> ReportAsync<T>(string report, string more = "") =>
        (await Admin.GetTicketingJsonAsync<ReportResponse<T>>(
            "/api/v1/" + Range($"reports/{report}") + more, Token))!;

    /// <summary>From yesterday until after the events, which are a month away.</summary>
    private static string Range(string path)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        return $"{path}?from={today.AddDays(-1):yyyy-MM-dd}&to={today.AddDays(40):yyyy-MM-dd}";
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(Reporting);
        await connection.ExecuteAsync(sql);
    }

    private async Task<List<string>> ReadRowVersionsAsync()
    {
        await using var connection = new SqlConnection(Reporting);

        return (await connection.QueryAsync<string>(
            """
            SELECT CONVERT(varchar(20), RowVersion, 1) FROM Orders WHERE OrganizationId = @OrganizationId
            UNION ALL
            SELECT CONVERT(varchar(20), RowVersion, 1) FROM Tickets WHERE OrganizationId = @OrganizationId
            ORDER BY 1;
            """,
            new { Tenant.OrganizationId })).AsList();
    }
}
