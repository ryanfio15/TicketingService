using Microsoft.Extensions.Options;
using Ticketing.Application.Reporting;

namespace Ticketing.Worker.Reporting;

/// <summary>
/// Keeps the sales rollups current, and rebuilds a longer span nightly
/// (spec sections 12.7 and 13).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own context.</param>
/// <param name="options">Interval and lookback.</param>
/// <param name="timeProvider">The clock the timer runs on.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// Each pass recomputes a span of days from the order tables rather than applying deltas as
/// events arrive. Spec section 12.7 describes the incremental arrangement, and this deliberately
/// departs from it: an increment is permanently wrong the first time an event is missed or
/// applied twice, the drift is silent, and the only thing that finds it is the nightly rebuild
/// the spec already requires. Keeping one path rather than two removes the class of bug where
/// the two disagree, and makes every pass idempotent.
///
/// The job declares no tenant and iterates organizations explicitly, so the EF query filters are
/// bypassed in the repository's own SQL rather than silently binding <c>Guid.Empty</c> (ADR 0007).
/// </remarks>
internal sealed partial class ReportRollupJob(
    IServiceScopeFactory services,
    IOptions<ReportRollupOptions> options,
    TimeProvider timeProvider,
    ILogger<ReportRollupJob> logger) : BackgroundService
{
    private DateOnly _lastNightlyRebuild = DateOnly.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;

        JobStarted(logger, settings.IntervalSeconds, settings.LookbackDays);

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(settings.IntervalSeconds),
            timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await RunPassAsync(settings, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // A background loop must not die on one bad pass.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PassFailed(logger, ex);
            }
        }
    }

    private async Task RunPassAsync(
        ReportRollupOptions settings,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        // The nightly pass replaces the short one for that tick rather than running alongside it:
        // it covers the same days and more, so doing both would rebuild the recent span twice.
        var nightly = now.Hour == settings.NightlyRebuildHourUtc && _lastNightlyRebuild != today;

        var lookback = nightly ? settings.NightlyRebuildDays : settings.LookbackDays;

        await using var scope = services.CreateAsyncScope();
        var reporting = scope.ServiceProvider.GetRequiredService<IReportingRepository>();

        // Only organizations with recent confirmed orders. Rebuilding a span for a tenant that
        // sold nothing is a delete and an insert of zero rows, and on an installation with many
        // quiet tenants that is most of the pass.
        var organizations = await reporting
            .ListOrganizationsWithActivityAsync(
                now.AddDays(-lookback - 1),
                cancellationToken)
            .ConfigureAwait(false);

        var rebuilt = 0;

        foreach (var organizationId in organizations)
        {
            rebuilt += await reporting
                .RebuildSalesRollupsAsync(
                    organizationId,
                    today.AddDays(-lookback),
                    today,
                    now,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (nightly)
        {
            _lastNightlyRebuild = today;
            NightlyRebuildDone(logger, organizations.Count, lookback, rebuilt);
        }
        else if (rebuilt > 0)
        {
            RollupsRebuilt(logger, rebuilt, organizations.Count);
        }
    }

    [LoggerMessage(
        EventId = 1600,
        Level = LogLevel.Information,
        Message = "Report rollups started. Interval {IntervalSeconds}s, lookback {LookbackDays}d.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds, int lookbackDays);

    [LoggerMessage(
        EventId = 1601,
        Level = LogLevel.Debug,
        Message = "Rebuilt {Rows} rollup rows across {Organizations} organizations.")]
    private static partial void RollupsRebuilt(ILogger logger, int rows, int organizations);

    [LoggerMessage(
        EventId = 1602,
        Level = LogLevel.Information,
        Message = "Nightly rebuild covered {Organizations} organizations over {Days} days, {Rows} rows.")]
    private static partial void NightlyRebuildDone(
        ILogger logger,
        int organizations,
        int days,
        int rows);

    [LoggerMessage(
        EventId = 1603,
        Level = LogLevel.Error,
        Message = "Report rollup pass failed. Figures stay as they were and the next pass retries.")]
    private static partial void PassFailed(ILogger logger, Exception exception);
}
