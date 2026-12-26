using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Ticketing.Api.Configuration;

/// <summary>
/// Liveness and readiness endpoints used by the load balancer and the container orchestrator
/// (docs/design/phase1.md section 13).
/// </summary>
public static class HealthCheckExtensions
{
    /// <summary>Tag marking a check as part of readiness.</summary>
    public const string ReadyTag = "ready";

    /// <summary>How long any one readiness check may take before it counts as unhealthy.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Registers dependency health checks.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection, for chaining.</returns>
    /// <remarks>
    /// Connection strings are resolved from the container when a check runs, not read here.
    /// Reading them at registration captures whatever <c>builder.Configuration</c> held at
    /// that moment, so later sources, such as the ones a test host adds, would be ignored.
    /// </remarks>
    public static IServiceCollection AddTicketingHealthChecks(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);


        // Every check is bounded. A readiness probe exists to tell a load balancer whether to
        // send traffic, and a load balancer waits seconds, not minutes -- an unbounded check
        // against an unreachable dependency can hang for far longer than that, which turns the
        // probe into a slower way of finding out nothing. A timeout counts as a failure.
        //
        // What a failure means differs by dependency (ADR 0011). Without SQL nothing can be sold,
        // so it is Unhealthy and answers 503. Redis and RabbitMQ only degrade the service --
        // availability is read from SQL, rate limits fail open, events wait in the outbox -- and
        // every instance shares them, so a 503 would take all of them out of rotation at once.
        services.AddHealthChecks()
            .AddSqlServer(
                connectionStringFactory: sp => ConnectionString(sp, "Ticketing"),
                name: "sql",
                tags: [ReadyTag],
                timeout: ProbeTimeout)
            .AddRedis(
                connectionStringFactory: sp => ConnectionString(sp, "Redis"),
                name: "redis",
                failureStatus: HealthStatus.Degraded,
                tags: [ReadyTag],
                timeout: ProbeTimeout)
            .Add(new HealthCheckRegistration(
                "rabbitmq",
                sp => new RabbitMqHealthCheck(ConnectionString(sp, "RabbitMq")),
                failureStatus: HealthStatus.Degraded,
                tags: [ReadyTag],
                timeout: ProbeTimeout));

        return services;
    }

    /// <summary>Maps the liveness and readiness endpoints.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IEndpointRouteBuilder MapTicketingHealthChecks(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Liveness answers "is this process up". It must run no dependency checks: if it
        // failed when the database blipped, the orchestrator would kill healthy instances
        // and turn a brief outage into a restart storm.
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = _ => false,
            ResponseWriter = WriteResponse,
            AllowCachingResponses = false,
        }).AllowAnonymous();

        // Readiness answers "can this instance serve traffic". It reports SQL, Redis and
        // RabbitMQ, but only SQL takes the instance out of rotation: Degraded answers 200.
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(ReadyTag),
            ResponseWriter = WriteResponse,
            AllowCachingResponses = false,
        }).AllowAnonymous();

        return app;
    }

    private static string ConnectionString(IServiceProvider services, string name) =>
        services.GetRequiredService<IConfiguration>().GetConnectionString(name)
        ?? throw new InvalidOperationException($"Connection string '{name}' is not configured.");

    private static async Task WriteResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";

        // Deliberately terse: the body is read by infrastructure, and exception detail from a
        // failing dependency can carry a connection string.
        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                durationMs = entry.Value.Duration.TotalMilliseconds,
            }),
        };

        await context.Response
            .WriteAsync(JsonSerializer.Serialize(payload), context.RequestAborted)
            .ConfigureAwait(false);
    }
}
