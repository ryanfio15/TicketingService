using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Ticketing.Application.Abstractions;

namespace Ticketing.Api.Observability;

/// <summary>
/// Traces and metrics (spec section 13).
/// </summary>
/// <remarks>
/// Exported over OTLP, which is the one protocol every backend now accepts. For the Azure target
/// the route is the OpenTelemetry Collector's Azure Monitor exporter, or Application Insights'
/// own OTLP ingestion — both take this unchanged, which is why no vendor package is referenced
/// here. Adding <c>Azure.Monitor.OpenTelemetry.AspNetCore</c> would shorten the deployment by one
/// hop and is a package decision for the maintainer, not something to slip in.
///
/// Exporting is off unless an endpoint is configured. A host with no collector must not spend
/// every request's budget on connection attempts to localhost, and the instrumentation is still
/// worth registering: <c>/metrics</c>-style scraping and in-process diagnostics both work from
/// the same meters.
/// </remarks>
public static class TelemetryExtensions
{
    /// <summary>Registers tracing, metrics and the business instruments.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Configuration, for the OTLP endpoint.</param>
    /// <param name="serviceName">What this process calls itself in traces.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddTicketingTelemetry(
        this IServiceCollection services,
        IConfiguration configuration,
        string serviceName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // TicketingMetrics itself is registered by AddInfrastructure, because the worker records
        // the same instruments. Recording a counter nobody collects costs almost nothing, so the
        // instrumentation is never made conditional: code paths that differ between environments
        // are the shape of bug ADR 0007 is about.
        var endpoint = configuration["Otlp:Endpoint"];

        var builder = services
            .AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName,
                serviceVersion: typeof(TelemetryExtensions).Assembly.GetName().Version?.ToString()));

        builder.WithMetrics(metrics =>
        {
            metrics
                .AddMeter(TicketingMetrics.MeterName)

                // Request latency by endpoint, which spec section 13 wants at p50/p95/p99. The
                // percentiles are computed by the backend from this histogram rather than here:
                // percentiles cannot be averaged across instances, so pre-aggregating them in
                // process would produce numbers that are wrong the moment there are two.
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation();

            // Process and GC metrics would come from OpenTelemetry.Instrumentation.Runtime,
            // which is not among the pinned packages. Left out rather than added unasked
            // (CLAUDE.md); spec section 13's "SQL pool use" is the part that matters here and
            // the SqlClient instrumentation below carries it.

            if (!string.IsNullOrWhiteSpace(endpoint))
            {
                metrics.AddOtlpExporter(exporter => exporter.Endpoint = new Uri(endpoint));
            }
        });

        builder.WithTracing(tracing =>
        {
            tracing
                .AddAspNetCoreInstrumentation(options =>
                {
                    // Health probes would otherwise dominate the trace volume and tell nobody
                    // anything: the load balancer calls them every few seconds forever.
                    options.Filter = context =>
                        !context.Request.Path.StartsWithSegments("/health");
                })
                .AddHttpClientInstrumentation()

                // Spec section 13: one request followed through SQL and the queue into the
                // worker. The SQL instrumentation is what makes a slow endpoint attributable to
                // a statement rather than to a guess.
                .AddSqlClientInstrumentation();

            if (!string.IsNullOrWhiteSpace(endpoint))
            {
                tracing.AddOtlpExporter(exporter => exporter.Endpoint = new Uri(endpoint));
            }
        });

        return services;
    }
}
