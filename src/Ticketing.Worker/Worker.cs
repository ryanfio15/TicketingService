namespace Ticketing.Worker;

/// <summary>
/// Placeholder so the worker host has something to run. Replaced in M3 by the hold-expiry
/// sweep and in M4 by outbox dispatch. See docs/design/phase1.md section 13.
/// </summary>
internal sealed partial class PlaceholderWorker(ILogger<PlaceholderWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        WorkerStarted(logger);
        return Task.CompletedTask;
    }

    // CA1848: log through the [LoggerMessage] source generator rather than the ILogger
    // extension methods. This is the pattern for the whole repo -- the extension methods box
    // their arguments and format eagerly, which shows up on the hot paths the spec's latency
    // targets cover.
    [LoggerMessage(
        EventId = 1000,
        Level = LogLevel.Information,
        Message = "Ticketing worker started. No jobs registered yet.")]
    private static partial void WorkerStarted(ILogger logger);
}
