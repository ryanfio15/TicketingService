using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Ticketing.Api.Authentication;

/// <summary>
/// Configures JWT bearer validation from <see cref="TicketingAuthenticationOptions"/>.
/// </summary>
/// <remarks>
/// Deliberately an <see cref="IConfigureNamedOptions{T}"/> rather than an inline lambda at
/// registration time. Reading configuration during <c>AddJwtBearer</c> captures whatever
/// <c>builder.Configuration</c> held at that moment, and configuration sources added later,
/// as <c>WebApplicationFactory</c> does in tests, are then silently ignored. Resolving from
/// the container instead means the fully merged configuration always wins.
/// </remarks>
internal sealed class ConfigureJwtBearerOptions(
    IOptions<TicketingAuthenticationOptions> options,
    IHostEnvironment environment)
    : IConfigureNamedOptions<JwtBearerOptions>
{
    public void Configure(JwtBearerOptions jwtOptions) => Configure(Options.DefaultName, jwtOptions);

    public void Configure(string? name, JwtBearerOptions jwtOptions)
    {
        ArgumentNullException.ThrowIfNull(jwtOptions);

        if (name is not null && !string.Equals(name, JwtBearerDefaults.AuthenticationScheme, StringComparison.Ordinal))
        {
            return;
        }

        var settings = options.Value;

        jwtOptions.Authority = settings.Authority;
        jwtOptions.Audience = settings.Audience;
        jwtOptions.RequireHttpsMetadata = settings.RequireHttpsMetadata;

        // Keep the original claim names. The default mapping rewrites sub, roles and scope
        // into long WS-Federation URIs, which makes every claim lookup in this codebase
        // disagree with what the token actually contains.
        jwtOptions.MapInboundClaims = false;

        jwtOptions.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = settings.Authority,
            ValidateAudience = true,
            ValidAudience = settings.Audience,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,

            // Spec section 5: 30 seconds, not the 5-minute framework default, which would
            // keep an expired token working far longer than intended.
            ClockSkew = TimeSpan.FromSeconds(30),

            NameClaimType = "preferred_username",

            // Keycloak's realm-roles mapper writes a flat "roles" array (see the
            // realm-roles-as-roles-claim mapper in docker/keycloak/ticketing-realm.json).
            // With MapInboundClaims off nothing rewrites it, so this must name the claim the
            // token actually carries. Naming ClaimTypes.Role instead made every role policy
            // look for a claim no Keycloak token contains: authentication succeeded and every
            // role-protected endpoint answered 403.
            RoleClaimType = "roles",
        };

        if (!string.IsNullOrEmpty(settings.TestSigningKey)
            && environment.IsEnvironment(AuthenticationExtensions.TestingEnvironment))
        {
            // Tests mint their own tokens rather than standing up Keycloak. The key is
            // accepted only in the Testing environment, enforced by options validation, and
            // authorization itself is never bypassed.
            jwtOptions.Authority = null;
            jwtOptions.MetadataAddress = string.Empty;
            jwtOptions.RequireHttpsMetadata = false;
            jwtOptions.TokenValidationParameters.IssuerSigningKey =
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.TestSigningKey));
        }
    }
}
