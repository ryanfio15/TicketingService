using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Api.Startup;

/// <summary>
/// Prepares the API before it opens its port, so a new instance does not make its first callers wait.
/// </summary>
/// <param name="options">How much to prepare, and for how long at most.</param>
/// <param name="warmer">Opens the database and Redis connections.</param>
/// <param name="bearer">Holds the identity provider's keys, fetched on first use.</param>
/// <param name="timeProvider">Clock for the time limit.</param>
/// <param name="logger">Where a failure is reported.</param>
public sealed partial class WarmUpService(
    IOptions<WarmUpOptions> options,
    ConnectionWarmer warmer,
    IOptionsMonitor<JwtBearerOptions> bearer,
    TimeProvider timeProvider,
    ILogger<WarmUpService> logger) : IHostedLifecycleService
{
    /// <summary>Runs before any hosted service starts, and so before the port opens.</summary>
    /// <param name="cancellationToken">Cancels startup.</param>
    /// <returns>A task that completes when the API is ready, or the time is up.</returns>
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;

        if (settings.ConnectionsPerShard == 0)
        {
            return;
        }

        using var limit = new CancellationTokenSource(
            TimeSpan.FromSeconds(settings.TimeoutSeconds), timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, limit.Token);

        try
        {
            await warmer.WarmAsync(settings.ConnectionsPerShard, linked.Token).ConfigureAwait(false);

            if (bearer.Get(JwtBearerDefaults.AuthenticationScheme).ConfigurationManager is { } keys)
            {
                await keys.GetConfigurationAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A store that is down is the readiness check's business. Refusing to start would keep the
            // API down after the store is back.
            WarmUpIncomplete(logger, exception);
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The API starts without being fully warmed up. Its first requests may be slow.")]
    private static partial void WarmUpIncomplete(ILogger logger, Exception exception);
}
