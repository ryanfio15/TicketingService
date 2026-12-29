using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Ticketing.Application.Abstractions;
using Ticketing.Domain.Webhooks;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Reporting;
using Ticketing.Infrastructure.Sharding;
using Ticketing.Worker.Messaging;

namespace Ticketing.Worker.Observability;

/// <summary>
/// The worker's traces and metrics, including the backlog gauges (spec section 13).
/// </summary>
/// <remarks>
/// The lag measurements live here rather than in the API because only the worker can answer them
/// honestly: outbox lag is the age of the oldest undispatched event, and the process that
/// dispatches is the one that knows whether it is keeping up. Asking the API would produce a
/// number that looks the same and means nothing about whether anything is draining the queue.
///
/// They are observable gauges, read on collection rather than pushed, because they are levels and
/// not events. A counter of "events dispatched" cannot answer "are we behind", which is the
/// question the section 13 alert on 30-second outbox lag is actually asking.
/// </remarks>
public static class WorkerTelemetryExtensions
{
    /// <summary>Registers the worker's telemetry and backlog gauges.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Configuration, for the OTLP endpoint.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddWorkerTelemetry(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton<WorkerBacklogMetrics>();

        var endpoint = configuration["Otlp:Endpoint"];

        var builder = services
            .AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("ticketing-worker"));

        builder.WithMetrics(metrics =>
        {
            metrics
                .AddMeter(TicketingMetrics.MeterName)
                .AddMeter(WorkerBacklogMetrics.MeterName)
                .AddHttpClientInstrumentation();

            if (!string.IsNullOrWhiteSpace(endpoint))
            {
                metrics.AddOtlpExporter(exporter => exporter.Endpoint = new Uri(endpoint));
            }
        });

        builder.WithTracing(tracing =>
        {
            // Spec section 13 follows one request from the API through the queue into the worker.
            // The worker's half of that is its SQL and outbound HTTP.
            tracing
                .AddHttpClientInstrumentation()
                .AddSqlClientInstrumentation();

            if (!string.IsNullOrWhiteSpace(endpoint))
            {
                tracing.AddOtlpExporter(exporter => exporter.Endpoint = new Uri(endpoint));
            }
        });

        return services;
    }
}

/// <summary>
/// How far behind each queue is (spec section 13's system metrics).
/// </summary>
/// <param name="meterFactory">The host's meter factory.</param>
/// <param name="shards">The databases to measure. Each reading carries its shard's name.</param>
/// <param name="outbox">The attempt limit, past which an event counts as abandoned.</param>
/// <param name="timeProvider">The clock the ages are measured against.</param>
/// <remarks>
/// Every gauge answers with zero when it cannot read the database. A metrics callback that threw
/// would take the whole collection cycle with it, losing the business counters as well — and a
/// backlog gauge that disappears during an outage is the moment somebody most needs the other
/// numbers.
/// </remarks>
public sealed class WorkerBacklogMetrics : IDisposable
{
    /// <summary>The meter name the worker's telemetry subscribes to.</summary>
    public const string MeterName = "Ticketing.Worker";

    private readonly Meter _meter;

    /// <summary>Creates the gauges.</summary>
    public WorkerBacklogMetrics(
        IMeterFactory meterFactory,
        ShardScopes shards,
        IOptions<OutboxDispatchOptions> outbox,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        ArgumentNullException.ThrowIfNull(shards);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _meter = meterFactory.Create(MeterName);

        _meter.CreateObservableGauge(
            "ticketing.outbox.lag",
            () => Measure(shards, context =>
            {
                var oldest = context.OutboxMessages
                    .IgnoreQueryFilters()
                    .Where(m => m.DispatchedAt == null)
                    .Min(m => (DateTimeOffset?)m.OccurredAt);

                return oldest is null ? 0 : (timeProvider.GetUtcNow() - oldest.Value).TotalSeconds;
            }),
            unit: "s",
            description: "Age of the oldest undispatched outbox event. The section 13 alert "
                + "fires above 30 seconds.");

        _meter.CreateObservableGauge(
            "ticketing.outbox.abandoned",
            () => Measure(shards, context => context.OutboxMessages
                .IgnoreQueryFilters()
                .Count(m => m.DispatchedAt == null
                    && m.AttemptCount >= outbox.Value.MaxAttempts)),
            unit: "{event}",
            description: "Events the broker refused too many times. They are not retried, and an "
                + "outage does not cause them.");

        _meter.CreateObservableGauge(
            "ticketing.holds.expiry_lag",
            () => Measure(shards, context =>
            {
                var oldest = context.Holds
                    .IgnoreQueryFilters()
                    .Where(h => h.Status == Domain.Inventory.HoldStatus.Active
                        && h.ExpiresAt < timeProvider.GetUtcNow())
                    .Min(h => (DateTimeOffset?)h.ExpiresAt);

                return oldest is null ? 0 : (timeProvider.GetUtcNow() - oldest.Value).TotalSeconds;
            }),
            unit: "s",
            description: "How long the most overdue hold has been waiting for the sweep. Units "
                + "sitting here are units nobody can buy.");

        _meter.CreateObservableGauge(
            "ticketing.webhooks.pending",
            () => Measure(shards, context => context.WebhookDeliveries
                .IgnoreQueryFilters()
                .Count(d => d.Status == WebhookDeliveryStatus.Pending)),
            unit: "{delivery}",
            description: "Webhook deliveries waiting for an attempt.");

        _meter.CreateObservableGauge(
            "ticketing.webhooks.dead_lettered",
            () => Measure(shards, context => context.WebhookDeliveries
                .IgnoreQueryFilters()
                .Count(d => d.Status == WebhookDeliveryStatus.DeadLettered)),
            unit: "{delivery}",
            description: "Deliveries that exhausted their retry window and need an admin.");

        _meter.CreateObservableGauge(
            "ticketing.reconciliation.open_findings",
            () => Measure(shards, context => context.ReconciliationFindings
                .IgnoreQueryFilters()
                .Count(f => f.ResolvedAt == null)),
            unit: "{finding}",
            description: "Unresolved reconciliation discrepancies. Section 13 alerts on any "
                + "inventory drift and on reconciliation exceptions.");

        _meter.CreateObservableGauge(
            "ticketing.reporting.lag",
            () => MeasureWith(
                shards,
                provider => provider.GetRequiredService<ReportingCopier>().ReadLag().TotalSeconds),
            unit: "s",
            description: "How far behind lists and reports are.");
    }

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();

    private static List<Measurement<double>> Measure(
        ShardScopes shards,
        Func<TicketingDbContext, double> read) =>
        MeasureWith(shards, provider => read(provider.GetRequiredService<TicketingDbContext>()));

    private static List<Measurement<double>> MeasureWith(
        ShardScopes shards,
        Func<IServiceProvider, double> read) =>
        [.. shards.All.Select(shard => new Measurement<double>(
            Read(shard, read),
            new KeyValuePair<string, object?>("shard", shard.Name)))];

    private static double Read(ShardScope shard, Func<IServiceProvider, double> read)
    {
        try
        {
            using var scope = shard.CreateAsyncScope();

            return read(scope.ServiceProvider);
        }
#pragma warning disable CA1031 // A metrics callback must not take the collection cycle with it.
        catch (Exception)
#pragma warning restore CA1031
        {
            return 0;
        }
    }
}
