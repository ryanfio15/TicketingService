using Asp.Versioning;
using Microsoft.OpenApi;

namespace Ticketing.Api.Configuration;

/// <summary>
/// URL-segment API versioning with one OpenAPI document per version, and the supported
/// versions reported back on every response (docs/design/phase1.md section 4).
/// </summary>
public static class ApiVersioningExtensions
{
    /// <summary>Registers versioning and its OpenAPI integration.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddTicketingApiVersioning(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services
            .AddApiVersioning(options =>
            {
                options.DefaultApiVersion = new ApiVersion(1, 0);

                // Lets clients discover a new version without reading the changelog, and
                // carries the Deprecation and Sunset headers when a version is retired.
                options.ReportApiVersions = true;

                options.ApiVersionReader = new UrlSegmentApiVersionReader();
            })
            .AddMvc()
            .AddApiExplorer(options =>
            {
                // Produces the "v1" substitution used in route templates and group names.
                options.GroupNameFormat = "'v'VVV";
                options.SubstituteApiVersionInUrl = true;
            })
            // Registering OpenAPI through the versioning builder rather than
            // services.AddOpenApi is what generates a document per discovered version
            // instead of one hand-named document that drifts as versions are added.
            .AddOpenApi(ConfigureDocument);

        return services;
    }

    private static void ConfigureDocument(Asp.Versioning.OpenApi.VersionedOpenApiOptions versioned)
    {
        // VersionedOpenApiOptions.Document is the per-version OpenApiOptions.
        versioned.Document.AddDocumentTransformer((document, _, _) =>
        {
            document.Info ??= new OpenApiInfo();
            document.Info.Title = "Ticketing Core API";
            document.Info.Description =
                "Generic ticketing backbone: create, sell, issue and validate tickets for "
                + "anything with limited capacity.";

            // The framework fills `servers` with whatever address this process happened to bind,
            // which makes the document differ between a developer's machine, CI and production
            // while describing an identical API. Replaced with a relative server so the contract
            // records what the API *is* rather than where it was generated -- without this the
            // committed openapi/v1.json drifts on every run and the CI contract check is
            // unusable. A relative URL is valid OpenAPI and resolves against wherever the
            // document was fetched from, which is what a client wants anyway.
            document.Servers = [new OpenApiServer { Url = "/" }];

            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??=
                new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal);

            // Both schemes from spec section 4 are declared, so generated partner SDKs know
            // how to authenticate without being told separately.
            document.Components.SecuritySchemes["bearerAuth"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = "JWT issued by the organization's OpenID Connect provider.",
            };

            document.Components.SecuritySchemes["partnerApiKey"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                Name = "X-Api-Key",
                In = ParameterLocation.Header,
                Description = "Partner API key, for integrations not using OAuth.",
            };

            return Task.CompletedTask;
        });
    }
}
