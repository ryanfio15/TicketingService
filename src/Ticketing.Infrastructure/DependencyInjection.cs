using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Admin;
using Ticketing.Application.Auditing;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Inventory;
using Ticketing.Infrastructure.Admin;
using Ticketing.Infrastructure.Auditing;
using Ticketing.Infrastructure.Catalog;
using Ticketing.Infrastructure.Inventory;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Persistence.Seeding;

namespace Ticketing.Infrastructure;

/// <summary>
/// Wires the infrastructure implementations of the Application layer's ports. Called from the
/// composition root in the API and the worker, and nowhere else.
/// </summary>
public static class DependencyInjection
{
    /// <summary>Registers persistence and related services.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Application configuration.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // The connection string is resolved from the container when the context is built, not
        // read here. WebApplicationFactory adds its configuration sources during Build(), after
        // this method has run, so a registration-time read silently ignores a test's override
        // and the tests then write to whatever the committed appsettings points at -- which is
        // the developer's own database. Same reasoning as the JWT and health-check options.
        services.AddDbContext<TicketingDbContext>((serviceProvider, options) =>
            options.UseSqlServer(ConnectionString(serviceProvider), sql =>
            {
                // Transient SQL errors are retried around the whole transaction, so a retry
                // never repeats half a unit of work (spec section 13).
                sql.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(10),
                    errorNumbersToAdd: null);

                sql.MigrationsHistoryTable("__EFMigrationsHistory");
            }));

        // CLAUDE.md forbids DateTime.UtcNow anywhere; everything that needs the clock injects
        // TimeProvider, and tests substitute FakeTimeProvider. Registered here because this is
        // the composition root both the API and the worker call.
        services.TryAddSingleton(TimeProvider.System);

        // SeedOptions is bound by the composition root, not here: binding needs
        // Microsoft.Extensions.Options.ConfigurationExtensions, which the Web SDK provides to
        // the API but which this class library does not reference. See AddTicketingSeeding.
        services.AddScoped<DbSeeder>();

        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IAuditLog, EfAuditLog>();
        services.AddScoped<IAuditQuery, EfAuditQuery>();
        services.AddScoped<IVenueRepository, VenueRepository>();
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IProductReadinessReader, ProductReadinessReader>();
        services.AddScoped<ITicketTypeRepository, TicketTypeRepository>();
        services.AddScoped<ISlotRepository, SlotRepository>();
        services.AddScoped<IAppUserRepository, AppUserRepository>();
        services.AddScoped<IUserStatusReader, EfUserStatusReader>();

        // Hot paths: hand-written SQL on their own connections, bypassing the DbContext
        // (CLAUDE.md invariant 1, spec section 6).
        services.AddScoped<ISqlConnectionFactory, SqlConnectionFactory>();
        services.AddScoped<IInventoryRepository, InventoryRepository>();
        services.AddScoped<IInventoryPoolRepository, InventoryPoolRepository>();

        // Application services are plain classes called directly by controllers; there is no
        // mediator indirection (CLAUDE.md).
        services.AddScoped<VenueService>();
        services.AddScoped<ProductService>();
        services.AddScoped<TicketTypeService>();
        services.AddScoped<SlotService>();
        services.AddScoped<AuditService>();
        services.AddScoped<AppUserService>();
        services.AddScoped<InventoryService>();

        return services;
    }

    private static string ConnectionString(IServiceProvider serviceProvider) =>
        serviceProvider.GetRequiredService<IConfiguration>().GetConnectionString("Ticketing")
        ?? throw new InvalidOperationException("Connection string 'Ticketing' is not configured.");
}
