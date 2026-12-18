using Ticketing.Infrastructure.Persistence.Seeding;

namespace Ticketing.Api.Configuration;

/// <summary>
/// Binds the out-of-band organization provisioning options (ADR 0002).
/// </summary>
/// <remarks>
/// This lives in the API rather than in <c>AddInfrastructure</c> because binding a configuration
/// section to an options type needs <c>Microsoft.Extensions.Options.ConfigurationExtensions</c>,
/// which the Web SDK supplies here but which <c>Ticketing.Infrastructure</c> does not reference.
/// Adding it there would mean a new package, so the composition root does the binding instead.
/// </remarks>
public static class SeedingExtensions
{
    /// <summary>Registers and validates <see cref="SeedOptions"/>.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Application configuration.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddTicketingSeeding(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<SeedOptions>()
            .Bind(configuration.GetSection(SeedOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                options => options.OrganizationId != Guid.Empty,
                "Seed:OrganizationId must be a non-empty GUID matching the org_id claim the "
                + "OIDC provider issues.")
            .ValidateOnStart();

        return services;
    }
}
