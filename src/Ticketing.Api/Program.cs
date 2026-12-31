using System.Globalization;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Scalar.AspNetCore;
using Serilog;
using Ticketing.Api.Authentication;
using Ticketing.Api.Configuration;
using Ticketing.Api.Errors;
using Ticketing.Api.Idempotency;
using Ticketing.Api.Middleware;
using Ticketing.Api.Observability;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Api.Startup;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Orders;
using Ticketing.Contracts;
using Ticketing.Infrastructure;
using Ticketing.Infrastructure.Persistence.Seeding;

// A bootstrap logger so failures during startup itself are still structured and visible.
Log.Logger = new LoggerConfiguration()
    // Invariant culture: log output must not change shape with the host's locale, or
    // parsing and alerting break when the same service runs in a different region.
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog(
        (context, services, configuration) => configuration
            .ReadFrom.Configuration(context.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext(),
        // Leave the static Log.Logger alone. The bootstrap logger above can only be frozen
        // once, and WebApplicationFactory builds a fresh host per test class in the same
        // process; without this the second host dies with "the logger is already frozen".
        preserveStaticLogger: true);

    // The idempotency filter runs on every request but only acts on endpoints marked
    // [Idempotent], so a new money-taking endpoint opts in with an attribute rather than by
    // remembering to register a filter.
    builder.Services.AddScoped<IdempotencyFilter>();
    builder.Services.AddScoped<ShardRoutingFilter>();
    builder.Services
        .AddControllers(options =>
        {
            options.Filters.AddService<ShardRoutingFilter>(ShardRoutingFilter.Order);
            options.Filters.AddService<IdempotencyFilter>();
        })
        .AddJsonOptions(options =>
        {
            // Enums as names rather than numbers (ADR 0006). Kept in TicketingJson so tests and
            // any first-party client deserialise with exactly what the server produces.
            foreach (var converter in TicketingJson.Options.Converters)
            {
                options.JsonSerializerOptions.Converters.Add(converter);
            }
        });

    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<ITenantContext, HttpContextTenantContext>();
    builder.Services.AddScoped<ICurrentActor, HttpContextCurrentActor>();

    // Reads roles, so it lives here rather than in Infrastructure (spec section 11).
    builder.Services.AddScoped<IRefundAuthority, RoleRefundAuthority>();

    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddProblemDetails();

    builder.Services.AddTicketingApiVersioning();
    builder.Services.AddTicketingAuthentication(builder.Configuration, builder.Environment);
    builder.Services.AddTicketingCors(builder.Configuration);
    builder.Services.AddTicketingHealthChecks();
    builder.Services.AddTrustedProxies(builder.Configuration);
    builder.Services.AddTicketingRateLimiting(builder.Configuration);
    builder.Services.AddTicketingTelemetry(builder.Configuration, "ticketing-api");

    // Spec section 13's 1 MB request limit. Set on the server rather than per endpoint, because
    // the point is to reject an oversized body before it is buffered -- a per-action attribute
    // runs after model binding has already read it. The largest legitimate request is an offline
    // scan batch, which is a few hundred kilobytes of codes at the batch cap, so 1 MB leaves
    // headroom without inviting anybody to post a file.
    builder.Services.Configure<KestrelServerOptions>(kestrel =>
        kestrel.Limits.MaxRequestBodySize = 1024 * 1024);

    builder.Services.AddTicketingSeeding(builder.Configuration);

    builder.Services.AddOptions<WarmUpOptions>()
        .BindConfiguration(WarmUpOptions.SectionName)
        .ValidateDataAnnotations()
        .ValidateOnStart();
    builder.Services.AddHostedService<WarmUpService>();

    builder.Services.AddInfrastructure(builder.Configuration);

    var app = builder.Build();

    // Provisioning is an explicit, idempotent step, never part of startup (ADR 0002). With
    // --seed the process provisions the configured organization and exits without ever binding
    // a port, so a deploy pipeline can run it as its own task and several API instances
    // starting together cannot race each other.
    if (args.Contains("--seed", StringComparer.Ordinal))
    {
        await using var seedScope = app.Services.CreateAsyncScope();
        var seeder = seedScope.ServiceProvider.GetRequiredService<DbSeeder>();
        var created = await seeder.SeedAsync(CancellationToken.None).ConfigureAwait(false);

        Log.Information(
            created ? "Seeding provisioned the organization." : "Seeding found nothing to do.");

        return;
    }

    // Middleware order follows docs/design/phase1.md section 2:
    //   correlation id -> exception handler -> HTTPS/HSTS -> authentication -> user status
    //   -> rate limiter -> authorization -> API version resolution -> model validation
    //   -> controller.
    //
    // Correlation comes first so that everything after it, including the exception handler,
    // logs and returns the same id.
    app.UseMiddleware<CorrelationIdMiddleware>();

    // Before anything reads the caller's address or scheme. Does nothing until a proxy is trusted.
    app.UseForwardedHeaders();

    // Before the exception handler, so even a 500 carries them. A response that fails on the way
    // out is exactly the one most likely to echo something back.
    app.UseMiddleware<SecurityHeadersMiddleware>();

    app.UseExceptionHandler();

    // Serilog's request log replaces the framework's several-lines-per-request output and
    // inherits the correlation id pushed above.
    app.UseSerilogRequestLogging();

    if (!app.Environment.IsDevelopment())
    {
        app.UseHsts();
    }

    app.UseHttpsRedirection();

    // Before authentication and before the rate limiter, for two reasons. A preflight OPTIONS
    // carries no Authorization header by specification, so authenticating it would refuse it and
    // the browser would never send the real request; and a preflight must not spend one of that
    // caller's permits, which would halve the effective limit for every browser client. Being
    // ahead of the limiter also means a 429 still carries the headers that let the interface
    // read it, rather than surfacing in the browser as an opaque network error (ADR 0029).
    app.UseCors(CorsExtensions.PolicyName);

    app.UseAuthentication();

    // Immediately after authentication, so a withdrawn user is refused before anything else
    // reads their claims, and before the rate limiter spends a permit on a request that cannot
    // succeed. It has to come after authentication because it keys off the token's subject.
    app.UseMiddleware<UserStatusMiddleware>();

    // Between authentication and authorization, so limits partition by client_id (spec
    // section 5) and a withdrawn user has already been refused above.
    //
    // The tier lookup runs first because the limiter's partition selection is synchronous and
    // reading a channel's tier is I/O; this awaits it properly and parks the answer.
    app.UseMiddleware<RateLimitTierMiddleware>();
    app.UseRateLimiter();

    app.UseAuthorization();

    app.MapControllers();
    app.MapTicketingHealthChecks();

    // WithDocumentPerVersion emits /openapi/v1.json (and v2 when it exists) rather than a
    // single document that silently omits later versions.
    app.MapOpenApi().WithDocumentPerVersion();

    // Interactive docs. Open in development; M6 puts an admin login in front of it in
    // production, per spec section 4.
    if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment(AuthenticationExtensions.TestingEnvironment))
    {
        app.MapScalarApiReference("/docs", options => options
            .WithTitle("Ticketing Core API")
            .AddDocument("v1"));
    }

    await app.RunAsync().ConfigureAwait(false);
}
catch (HostAbortedException)
{
    // `dotnet ef` builds this host to read the DbContext configuration, then aborts it before
    // RunAsync. That is the tool working as designed, not a startup failure, so it must not be
    // logged as fatal. Rethrown so the tooling still sees it.
    throw;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Ticketing API terminated unexpectedly during startup.");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync().ConfigureAwait(false);
}

/// <summary>
/// Entry point, exposed as a public partial class so the integration tests can drive the real
/// application through <c>WebApplicationFactory&lt;Program&gt;</c> rather than a stubbed host.
/// Public rather than internal because xUnit test classes are public, and a public constructor
/// cannot take a less-accessible parameter type.
/// </summary>
public partial class Program;
