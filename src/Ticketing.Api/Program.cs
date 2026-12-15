using System.Globalization;
using Serilog;
using Ticketing.Api.Authentication;
using Ticketing.Api.Errors;
using Ticketing.Api.Middleware;
using Ticketing.Application.Abstractions;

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

    builder.Services.AddControllers();

    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<ITenantContext, HttpContextTenantContext>();

    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddProblemDetails();

    var app = builder.Build();

    // Middleware order follows docs/design/phase1.md section 2:
    //   correlation id -> exception handler -> HTTPS/HSTS -> authentication -> rate limiter
    //   -> authorization -> API version resolution -> model validation -> controller.
    //
    // Correlation comes first so that everything after it, including the exception handler,
    // logs and returns the same id.
    app.UseMiddleware<CorrelationIdMiddleware>();

    app.UseExceptionHandler();

    // Serilog's request log replaces the framework's several-lines-per-request output and
    // inherits the correlation id pushed above.
    app.UseSerilogRequestLogging();

    if (!app.Environment.IsDevelopment())
    {
        app.UseHsts();
    }

    app.UseHttpsRedirection();

    // Authentication, rate limiting and authorization are added in M1 steps 6 and 7.
    app.UseAuthorization();

    app.MapControllers();

    await app.RunAsync().ConfigureAwait(false);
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
