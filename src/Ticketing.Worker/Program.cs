using Ticketing.Worker;

// Background jobs (outbox dispatch, hold expiry sweep, webhook delivery, reconcilers)
// are registered here from M3 onward. See docs/design/phase1.md section 13.

var builder = Host.CreateApplicationBuilder(args);

// CLAUDE.md: never DateTime.UtcNow; everything takes TimeProvider.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHostedService<PlaceholderWorker>();

var host = builder.Build();

await host.RunAsync().ConfigureAwait(false);
