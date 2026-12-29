using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;
using Testcontainers.Redis;
using Ticketing.Application.Abstractions;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.IntegrationTests.Infrastructure;

/// <summary>
/// Tenant context the tests can point at whichever organization a case needs.
/// </summary>
public sealed class TestTenantContext : ITenantContext
{
    public Guid OrganizationId { get; set; }

    public Guid? ChannelId { get; set; }

    /// <inheritdoc />
    public Guid? VenueId { get; set; }
}

/// <summary>
/// One SQL Server container shared by the whole integration collection, with the real
/// migrations applied. CLAUDE.md forbids mocking DbContext or SQL, and the container is slow
/// to become healthy, so it is started once rather than per test class.
/// </summary>
public sealed class DatabaseFixture : IAsyncLifetime
{
    /// <summary>Name of the database the tests run against.</summary>
    /// <remarks>
    /// Testcontainers' own connection string points at <c>master</c>, and the tests used to run
    /// there. That is not what ships: production runs against a named database, and some DDL is
    /// only legal outside a system database — <c>ALTER DATABASE ... SET READ_COMMITTED_SNAPSHOT</c>
    /// among it, which spec section 6 requires. Running the migrations against <c>master</c>
    /// therefore tested a configuration no deployment uses, and silently skipped a setting the
    /// inventory hot path depends on.
    /// </remarks>
    public const string DatabaseName = "TicketingTests";

    /// <summary>
    /// Environment variable that, set to 1, gives every test host two more shards. What passes on one
    /// database has to pass on three.
    /// </summary>
    public const string ShardedRunVariable = "TICKETING_TEST_SHARDED";

    private readonly MsSqlContainer _container =
        new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();

    private string? _connectionString;

    private readonly Lazy<Task<string[]>> _shards;

    /// <summary>Prepares the containers without starting them.</summary>
    public DatabaseFixture() => _shards = new Lazy<Task<string[]>>(() => Task.WhenAll(
        CreateDatabaseAsync("TicketingShardControl", isShard: true),
        CreateDatabaseAsync("TicketingShard2", isShard: true),
        CreateDatabaseAsync("TicketingShard3", isShard: true),
        CreateDatabaseAsync("TicketingShardReporting")));

    /// <summary>Connection string for the containerised database.</summary>
    public string ConnectionString =>
        _connectionString ?? throw new InvalidOperationException("The fixture is not initialised.");

    /// <summary>Connection string for the containerised Redis.</summary>
    /// <remarks>
    /// Real Redis rather than an in-memory stand-in, for the same reason the database is real: the
    /// behaviour under test includes TTL expiry and key eviction, and a fake would only prove the
    /// fake works.
    /// </remarks>
    public string RedisConnectionString => _redis.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        // Started together: the SQL container takes the best part of a minute to become healthy,
        // and waiting for Redis afterwards would add to that for no reason.
        await Task.WhenAll(_container.StartAsync(), _redis.StartAsync());

        // Point every API host at this Redis. Without it they fall back to appsettings.json's
        // localhost:6379, which is a developer's compose container and nothing at all on a runner.
        // See TicketingApiFactory.RedisConnectionString for what that cost.
        TicketingApiFactory.RedisConnectionString = RedisConnectionString;

        var isSharded = Environment.GetEnvironmentVariable(ShardedRunVariable) == "1";

        _connectionString = await CreateDatabaseAsync(DatabaseName, isSharded);

        if (isSharded)
        {
            var shards = await GetShardsAsync();

            TicketingApiFactory.ExtraShards = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["two"] = shards[1],
                ["three"] = shards[2],
            };

            // Not the one of GetShardsAsync: a reporting database has one control database.
            TicketingApiFactory.ReportingConnectionString =
                await CreateDatabaseAsync("TicketingTestsReporting");
        }
    }

    /// <summary>
    /// A control database, two more shards and their reporting database, apart from the database the other
    /// tests share.
    /// </summary>
    /// <returns>Their connection strings, in that order.</returns>
    /// <remarks>Created the first time a test asks, because most test runs never do.</remarks>
    public Task<string[]> GetShardsAsync() => _shards.Value;

    private async Task<string> CreateDatabaseAsync(string name, bool isShard = false)
    {
        // The container only ever has master to begin with, so the target database is created
        // before anything points at it.
        await using (var master = new SqlConnection(_container.GetConnectionString()))
        {
            await master.OpenAsync();

            await using var create = master.CreateCommand();
#pragma warning disable CA2100 // The names are constants in this file.
            create.CommandText = $"IF DB_ID('{name}') IS NULL CREATE DATABASE [{name}];";
#pragma warning restore CA2100
            await create.ExecuteNonQueryAsync();

            // Every commit otherwise waits for the disk, and on a machine short of memory that has
            // taken longer than the 15 or 30 seconds a command is allowed, failing whichever test was
            // running. This only changes what survives the server crashing, and this one is thrown
            // away anyway: locking, isolation and atomicity, which the tests are about, stay the same.
            await using var relax = master.CreateCommand();
#pragma warning disable CA2100 // The names are constants in this file.
            relax.CommandText = $"ALTER DATABASE [{name}] SET DELAYED_DURABILITY = FORCED;";
#pragma warning restore CA2100
            await relax.ExecuteNonQueryAsync();
        }

        var connectionString = new SqlConnectionStringBuilder(_container.GetConnectionString())
        {
            InitialCatalog = name,

            // This also limits how long a caller may queue for a pooled connection. The concurrency
            // tests queue a thousand callers for a hundred connections, and on a slow machine the
            // last of them wait longer than the default 15 seconds.
            ConnectTimeout = 60,
        }.ConnectionString;

        // Apply the real migrations rather than EnsureCreated, so the tests exercise the
        // same DDL that ships. A migration that does not apply is a failing test.
        await using var context = CreateContext(new TestTenantContext(), connectionString);
        await context.Database.MigrateAsync();

        if (isShard)
        {
            await context.Database.ExecuteSqlAsync($"EXEC dbo.StartChangeTracking;");
        }

        return connectionString;
    }

    public async ValueTask DisposeAsync()
    {
        await _container.DisposeAsync();
        await _redis.DisposeAsync();
    }

    /// <summary>Builds a context bound to the container and the given tenant.</summary>
    /// <param name="tenantContext">The tenant the context should be scoped to.</param>
    /// <returns>A new context. The caller disposes it.</returns>
    public TicketingDbContext CreateContext(ITenantContext tenantContext) =>
        CreateContext(tenantContext, ConnectionString);

    /// <summary>Creates a context on one of the shards.</summary>
    /// <param name="tenantContext">The tenant the context acts for.</param>
    /// <param name="connectionString">The database.</param>
    /// <returns>A context the caller disposes.</returns>
    public static TicketingDbContext CreateContext(
        ITenantContext tenantContext,
        string connectionString)
    {
        var options = new DbContextOptionsBuilder<TicketingDbContext>()
            .UseSqlServer(connectionString)
            .Options;

        return new TicketingDbContext(options, tenantContext);
    }
}

/// <summary>Collection definition so every integration test class shares one container.</summary>
[CollectionDefinition(DatabaseCollection.Name)]
public sealed class DatabaseCollection : ICollectionFixture<DatabaseFixture>
{
    /// <summary>The collection name.</summary>
    public const string Name = "Database";
}
