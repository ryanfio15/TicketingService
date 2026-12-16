using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;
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
}

/// <summary>
/// One SQL Server container shared by the whole integration collection, with the real
/// migrations applied. CLAUDE.md forbids mocking DbContext or SQL, and the container is slow
/// to become healthy, so it is started once rather than per test class.
/// </summary>
public sealed class DatabaseFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container =
        new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    /// <summary>Connection string for the containerised database.</summary>
    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();

        // Apply the real migrations rather than EnsureCreated, so the tests exercise the
        // same DDL that ships. A migration that does not apply is a failing test.
        await using var context = CreateContext(new TestTenantContext());
        await context.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    /// <summary>Builds a context bound to the container and the given tenant.</summary>
    /// <param name="tenantContext">The tenant the context should be scoped to.</param>
    /// <returns>A new context. The caller disposes it.</returns>
    public TicketingDbContext CreateContext(ITenantContext tenantContext)
    {
        var options = new DbContextOptionsBuilder<TicketingDbContext>()
            .UseSqlServer(ConnectionString)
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
