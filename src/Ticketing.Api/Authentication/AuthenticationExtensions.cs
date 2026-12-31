using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;

namespace Ticketing.Api.Authentication;

/// <summary>
/// JWT bearer authentication against the external OpenID Connect provider. The API never
/// stores passwords and never issues tokens (docs/design/phase1.md section 5).
/// </summary>
public static class AuthenticationExtensions
{
    /// <summary>Environment name in which the symmetric test signing key is permitted.</summary>
    public const string TestingEnvironment = "Testing";

    /// <summary>Registers authentication and the authorization policies.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Application configuration.</param>
    /// <param name="environment">The host environment.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddTicketingAuthentication(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        services
            .AddOptions<TicketingAuthenticationOptions>()
            .Bind(configuration.GetSection(TicketingAuthenticationOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                options => options.RequireHttpsMetadata
                           || environment.IsDevelopment()
                           || environment.IsEnvironment(TestingEnvironment),
                "RequireHttpsMetadata may only be false in Development or Testing.")
            .Validate(
                options => string.IsNullOrEmpty(options.TestSigningKey)
                           || environment.IsEnvironment(TestingEnvironment),
                "TestSigningKey may only be set in the Testing environment.")
            .ValidateOnStart();

        // Bearer options are configured from the container, not from a lambda here, so that
        // configuration sources registered after this call still take effect.
        services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureJwtBearerOptions>();

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer();

        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.OrgAdmin, policy => policy.RequireRole(Roles.OrgAdmin))
            .AddPolicy(Policies.ProductManager, policy =>
                policy.RequireRole(Roles.OrgAdmin, Roles.ProductManager))
            .AddPolicy(Policies.RedeemTickets, policy =>
                policy.RequireAssertion(context =>
                    context.User.IsInRole(Roles.GateStaff)
                    || HasScope(context.User, Scopes.TicketsRedeem)))

            // Who may start an after-sale action at all. How much they may approve is a separate
            // question, answered per amount by IRefundAuthority -- a role check cannot express
            // "Support up to a limit, Finance without one" (spec section 11).
            .AddPolicy(Policies.AfterSale, policy =>
                policy.RequireRole(
                    Roles.OrgAdmin, Roles.Finance, Roles.Support, Roles.BoxOffice))

            // The platform plane (ADR 0031). Deliberately not one of the Roles above: those are
            // roles an organization's own administrator may grant, and this one must never be
            // grantable by the tenants it can see past. OrgAdmin is not accepted here either --
            // the most privileged role inside an organization still stops at its boundary.
            .AddPolicy(Policies.PlatformAdmin, policy =>
                policy.RequireRole(PlatformRoles.Administrator));

        return services;
    }

    private static bool HasScope(ClaimsPrincipal user, string scope) =>
        (user.FindFirst("scope")?.Value ?? string.Empty)
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Contains(scope, StringComparer.Ordinal);
}

/// <summary>Role names, mirroring docs/design/phase1.md section 5.</summary>
public static class Roles
{
    /// <summary>Everything in the organization, including users and partners.</summary>
    public const string OrgAdmin = "OrgAdmin";

    /// <summary>Venues, products, slots, ticket types, prices, capacity.</summary>
    public const string ProductManager = "ProductManager";

    /// <summary>Sell, look up orders, reissue tickets.</summary>
    public const string BoxOffice = "BoxOffice";

    /// <summary>Look up orders; refunds, voids and exchanges up to a configured amount.</summary>
    public const string Support = "Support";

    /// <summary>Reports, reconciliation, refunds of any amount.</summary>
    public const string Finance = "Finance";

    /// <summary>Redeem tickets and read manifests at assigned venues.</summary>
    public const string GateStaff = "GateStaff";
}

/// <summary>
/// Roles that belong to whoever runs this deployment, not to any organization in it.
/// </summary>
/// <remarks>
/// Separate from <see cref="Roles"/> on purpose, and <c>RoleNameConsistencyTests</c> depends on
/// that separation: every name in <see cref="Roles"/> must be an <c>AppUserRole</c> the domain
/// defines, because those are granted to people through the users endpoint. This one must not be,
/// because nothing in a tenant's own administration may hand it out.
///
/// In the single development realm it is granted beside the organization roles, which is a
/// development convenience and not the intended shape: ADR 0030 decision 4 requires it to come
/// from a realm the tenants do not administer.
/// </remarks>
public static class PlatformRoles
{
    /// <summary>May see every organization on this deployment, and what each has configured.</summary>
    public const string Administrator = "PlatformAdmin";
}

/// <summary>Scope names gating machine clients.</summary>
public static class Scopes
{
    /// <summary>Read catalog data.</summary>
    public const string CatalogRead = "catalog:read";

    /// <summary>Create and change catalog data.</summary>
    public const string CatalogWrite = "catalog:write";

    /// <summary>Create orders.</summary>
    public const string OrdersWrite = "orders:write";

    /// <summary>Redeem tickets.</summary>
    public const string TicketsRedeem = "tickets:redeem";

    /// <summary>Read reports.</summary>
    public const string ReportsRead = "reports:read";

    /// <summary>Manage users.</summary>
    public const string UsersManage = "users:manage";
}

/// <summary>Named authorization policies.</summary>
public static class Policies
{
    /// <summary>Organization administrators only.</summary>
    public const string OrgAdmin = nameof(OrgAdmin);

    /// <summary>Product managers, and administrators.</summary>
    public const string ProductManager = nameof(ProductManager);

    /// <summary>Gate staff, or a machine client holding tickets:redeem.</summary>
    public const string RedeemTickets = nameof(RedeemTickets);

    /// <summary>The platform plane: every organization, for whoever runs the deployment (ADR 0031).</summary>
    public const string PlatformAdmin = nameof(PlatformAdmin);

    /// <summary>Starting a refund, void or exchange (spec section 11).</summary>
    /// <remarks>
    /// Membership only. How much a caller may approve is answered per amount by
    /// <c>IRefundAuthority</c>, because "Support up to a limit, Finance without one" is not a
    /// role check.
    /// </remarks>
    public const string AfterSale = nameof(AfterSale);
}
