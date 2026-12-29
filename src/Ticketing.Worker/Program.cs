using Ticketing.Application.Abstractions;
using Ticketing.Application.Orders;
using Ticketing.Infrastructure;
using Ticketing.Infrastructure.Sharding;
using Ticketing.Worker;
using Ticketing.Worker.Catalog;
using Ticketing.Worker.Idempotency;
using Ticketing.Worker.Inventory;
using Ticketing.Worker.Messaging;
using Ticketing.Worker.Observability;
using Ticketing.Worker.Orders;
using Ticketing.Worker.Reconciliation;
using Ticketing.Worker.Reporting;
using Ticketing.Worker.Sharding;
using Ticketing.Worker.Webhooks;

// Background jobs. The hold expiry sweep lands in M3; outbox dispatch, webhook delivery and the
// reconcilers follow in M4. See docs/design/phase1.md section 13.

var builder = Host.CreateApplicationBuilder(args);

// Fail here rather than per pass. Every job resolves the connection string lazily, inside the
// scope it creates for its tick, so a missing one surfaces as an exception on each interval
// while the host cheerfully reports "Application started" -- the worker looks alive and does
// nothing. Options validation does not cover connection strings, so this is explicit.
if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Ticketing")))
{
    throw new InvalidOperationException(
        "Connection string 'Ticketing' is not configured. The worker needs the same database as "
        + "the API: see src/Ticketing.Worker/appsettings.json, or set "
        + "ConnectionStrings__Ticketing in the environment.");
}

// CLAUDE.md: never DateTime.UtcNow; everything takes TimeProvider.
builder.Services.AddSingleton(TimeProvider.System);

builder.Services
    .AddOptions<HoldExpiryOptions>()
    .Bind(builder.Configuration.GetSection(HoldExpiryOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

// The worker shares the API's infrastructure registrations, so the sweep uses the same
// conditional SQL the request path does rather than a second implementation of the same rules.
//
// It resolves ITenantContext from the container like everything else. The worker has no request
// and therefore no tenant, so the registration below reports Guid.Empty, and every query filter
// fails closed to zero rows. That is correct for this host: the one query the sweep runs is
// deliberately cross-tenant and bypasses the filters with its own SQL. Any future job that needs
// to read tenant-scoped data through EF must opt in explicitly rather than inherit access.
builder.Services.AddSingleton<ITenantContext, NoTenantContext>();
builder.Services.AddSingleton<ICurrentActor, WorkerActor>();
builder.Services.AddSingleton<IRefundAuthority, NoRefundAuthority>();
builder.Services.AddInfrastructure(builder.Configuration);

builder.Services
    .AddOptions<AllotmentReleaseOptions>()
    .Bind(builder.Configuration.GetSection(AllotmentReleaseOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services
    .AddOptions<IdempotencyPurgeOptions>()
    .Bind(builder.Configuration.GetSection(IdempotencyPurgeOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddWorkerTelemetry(builder.Configuration);

builder.Services.AddHostedService<HoldExpirySweep>();
builder.Services.AddHostedService<AllotmentReleaseJob>();
builder.Services
    .AddOptions<OutboxDispatchOptions>()
    .Bind(builder.Configuration.GetSection(OutboxDispatchOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services
    .AddOptions<OrderReconcilerOptions>()
    .Bind(builder.Configuration.GetSection(OrderReconcilerOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services
    .AddOptions<SplitOrderOptions>()
    .Bind(builder.Configuration.GetSection(SplitOrderOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services
    .AddOptions<ReconciliationOptions>()
    .Bind(builder.Configuration.GetSection(ReconciliationOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services
    .AddOptions<ReportRollupOptions>()
    .Bind(builder.Configuration.GetSection(ReportRollupOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services
    .AddOptions<ReportingCopyOptions>()
    .Bind(builder.Configuration.GetSection(ReportingCopyOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services
    .AddOptions<WebhookDeliveryOptions>()
    .Bind(builder.Configuration.GetSection(WebhookDeliveryOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services
    .AddOptions<SlotCancellationOptions>()
    .Bind(builder.Configuration.GetSection(SlotCancellationOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services
    .AddOptions<SharedDataOptions>()
    .Bind(builder.Configuration.GetSection(SharedDataOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddHostedService<SharedDataJob>();
builder.Services.AddHostedService<IdempotencyPurgeJob>();
builder.Services.AddHostedService<SlotCancellationJob>();
builder.Services.AddHostedService<OutboxDispatchJob>();
builder.Services.AddHostedService<OrderReconcilerJob>();
builder.Services.AddHostedService<SplitOrderJob>();
builder.Services.AddHostedService<WebhookDeliveryJob>();
builder.Services.AddHostedService<ReportRollupJob>();

if (!string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString(ShardCatalog.ReportingName)))
{
    builder.Services.AddHostedService<ReportingCopyJob>();
}

builder.Services.AddHostedService<DailyReconciliationJob>();

var host = builder.Build();

// The gauges exist only once this is constructed, and nothing else asks for it. Without this line
// the worker exports no backlog metrics and the alerts on them can never fire.
_ = host.Services.GetRequiredService<WorkerBacklogMetrics>();

await host.RunAsync().ConfigureAwait(false);
