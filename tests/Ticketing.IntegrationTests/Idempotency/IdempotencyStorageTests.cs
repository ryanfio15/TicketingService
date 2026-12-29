using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Idempotency;
using Ticketing.Domain.Idempotency;
using Ticketing.Infrastructure.Persistence;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Idempotency;

/// <summary>How idempotency records are stored and cleaned up (ADR 0018).</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class IdempotencyStorageTests(DatabaseFixture fixture) : IAsyncLifetime
{
    private const string Body = """{"name":"Café 東京 🎟","amount":"25.00"}""";

    private readonly TicketingApiFactory _factory = new()
    {
        ConfigurationOverrides = { ["ConnectionStrings:Ticketing"] = fixture.ConnectionString },
    };

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task ResponseBody_IsStoredCompressed_AndReadBackUnchanged()
    {
        var key = await AddAsync(DateTimeOffset.UtcNow, completed: true);

        await using var context = fixture.CreateContext(new TestTenantContext());

        (await context.IdempotencyRecords.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(r => r.Key == key, TestContext.Current.CancellationToken))
            .ResponseBody.ShouldBe(Body);

        // The first two bytes of every gzip stream.
        (await context.Database.SqlQuery<string>(
                $"SELECT CONVERT(varchar(4), SUBSTRING(ResponseBody, 1, 2), 2) AS Value FROM IdempotencyRecords WHERE [Key] = {key}")
            .SingleAsync(TestContext.Current.CancellationToken)).ShouldBe("1F8B");
    }

    [Fact]
    public async Task Purge_OldAndRecentRecords_DeletesOnlyTheOldOnes()
    {
        // Far in the past, so that records of other tests are never old enough to be counted.
        var now = new DateTimeOffset(2020, 1, 10, 0, 0, 0, TimeSpan.Zero);

        var oldCompleted = await AddAsync(now.AddHours(-25), completed: true);
        var oldInProgress = await AddAsync(now.AddMinutes(-16), completed: false);
        var recentCompleted = await AddAsync(now.AddHours(-23), completed: true);
        var recentInProgress = await AddAsync(now.AddMinutes(-14), completed: false);

        (await PurgeAsync(now, batchSize: 100)).ShouldBe(2);

        var left = await KeysAsync(oldCompleted, oldInProgress, recentCompleted, recentInProgress);

        left.ShouldBe([recentCompleted, recentInProgress], ignoreOrder: true);
    }

    [Fact]
    public async Task Purge_MoreThanOneBatch_NeverDeletesMoreThanTheBatchSize()
    {
        var now = new DateTimeOffset(2019, 1, 10, 0, 0, 0, TimeSpan.Zero);

        await AddAsync(now.AddHours(-25), completed: true);
        await AddAsync(now.AddHours(-25), completed: true);
        await AddAsync(now.AddHours(-1), completed: false);
        await AddAsync(now.AddHours(-1), completed: false);

        (await PurgeAsync(now, batchSize: 3)).ShouldBe(3);
        (await PurgeAsync(now, batchSize: 3)).ShouldBe(1);
    }

    [Fact]
    public async Task Migration_WithStoredResponses_KeepsThemInBothDirections()
    {
        var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"Migration{Guid.CreateVersion7():N}",
        }.ConnectionString;

        var options = new DbContextOptionsBuilder<TicketingDbContext>();
        TicketingDbOptions.Configure(options, connectionString);

        await using var context = new TicketingDbContext(options.Options, new TestTenantContext());
        var migrator = context.GetService<IMigrator>();

        try
        {
            await migrator.MigrateAsync("ShardDirectory", TestContext.Current.CancellationToken);

            await context.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO IdempotencyRecords
                    (Id, OrganizationId, ClientId, [Key], RequestHash, Status, ResponseCode, ResponseBody, CreatedAt)
                VALUES (NEWID(), NEWID(), 'client', 'key', 'hash', 2, 200, {Body}, SYSDATETIMEOFFSET());
                """,
                TestContext.Current.CancellationToken);

            await migrator.MigrateAsync(null, TestContext.Current.CancellationToken);

            (await context.IdempotencyRecords.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(TestContext.Current.CancellationToken)).ResponseBody.ShouldBe(Body);

            await migrator.MigrateAsync("ShardDirectory", TestContext.Current.CancellationToken);

            (await context.Database.SqlQuery<string>($"SELECT ResponseBody AS Value FROM IdempotencyRecords")
                .SingleAsync(TestContext.Current.CancellationToken)).ShouldBe(Body);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync(CancellationToken.None);
        }
    }

    private async Task<string> AddAsync(DateTimeOffset createdAt, bool completed)
    {
        var key = Guid.CreateVersion7().ToString();
        var organizationId = Guid.CreateVersion7();
        var record = IdempotencyRecord.Start(organizationId, "client", key, "hash", createdAt).Value;

        if (completed)
        {
            record.Complete(200, Body).IsSuccess.ShouldBeTrue();
        }

        await using var context = fixture.CreateContext(new TestTenantContext { OrganizationId = organizationId });
        context.IdempotencyRecords.Add(record);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        return key;
    }

    private async Task<int> PurgeAsync(DateTimeOffset now, int batchSize)
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().PurgeAsync(
            now.AddHours(-24), now.AddMinutes(-15), batchSize, TestContext.Current.CancellationToken);
    }

    private async Task<List<string>> KeysAsync(params string[] keys)
    {
        await using var context = fixture.CreateContext(new TestTenantContext());

        return await context.IdempotencyRecords.IgnoreQueryFilters()
            .Where(r => keys.Contains(r.Key)).Select(r => r.Key)
            .ToListAsync(TestContext.Current.CancellationToken);
    }
}
