using Ticketing.Application.Abstractions;
using Ticketing.Infrastructure;
using Ticketing.Worker;
using Ticketing.Worker.Idempotency;
using Ticketing.Worker.Inventory;
using Ticketing.Worker.Messaging;
using Ticketing.Worker.Orders;

// Background jobs. The hold expiry sweep lands in M3; outbox dispatch, webhook delivery and the
// reconcilers follow in M4. See docs/design/phase1.md section 13.

var builder = Host.CreateApplicationBuilder(args);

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

builder.Services.AddHostedService<IdempotencyPurgeJob>();
builder.Services.AddHostedService<OutboxDispatchJob>();
builder.Services.AddHostedService<OrderReconcilerJob>();

var host = builder.Build();

await host.RunAsync().ConfigureAwait(false);
