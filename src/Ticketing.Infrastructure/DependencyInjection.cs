using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

        var connectionString = configuration.GetConnectionString("Ticketing")
            ?? throw new InvalidOperationException(
                "Connection string 'Ticketing' is not configured.");

        services.AddDbContext<TicketingDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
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

        return services;
    }
}
