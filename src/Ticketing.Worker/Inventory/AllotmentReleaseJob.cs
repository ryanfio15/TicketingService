using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;

namespace Ticketing.Worker.Inventory;

/// <summary>
/// Returns unsold allotment units to their shared pools once the release time passes
/// (docs/design/phase1.md section 6).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own repository and connection.</param>
/// <param name="options">Interval and batch size.</param>
/// <param name="timeProvider">The clock release times are judged against.</param>
/// <param name="jobLock">Keeps the job to one worker instance at a time.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// A partner allotment is units withheld from everyone else. Releasing them a few hours before
/// the slot is what stops a half-sold partner block becoming empty seats, so this job is a
/// revenue mechanism rather than housekeeping.
/// </para>
/// <para>
/// It runs far less often than the hold sweep because a release time is a planned moment hours
/// ahead, not a ten-minute timer. A minute of lateness on a release is unnoticeable; a minute of
/// lateness on a hold is a buyer staring at a sold-out slot.
/// </para>
/// </remarks>
internal sealed partial class AllotmentReleaseJob(
    IServiceScopeFactory services,
    IOptions<AllotmentReleaseOptions> options,
    TimeProvider timeProvider,
    IJobLock jobLock,
    ILogger<AllotmentReleaseJob> logger) : LockedJobService(jobLock, timeProvider)
{
    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() =>
        JobStarted(logger, options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnPassFailed(Exception exception) => JobFailed(logger, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var total = 0;

        for (var pass = 0; pass < settings.MaxPassesPerTick; pass++)
        {
            await using var scope = services.CreateAsyncScope();
            var inventory = scope.ServiceProvider.GetRequiredService<IInventoryRepository>();

            var released = await inventory
                .ReleaseDueAllotmentsAsync(
                    Clock.GetUtcNow(),
                    settings.BatchSize,
                    cancellationToken)
                .ConfigureAwait(false);

            total += released;

            if (released < settings.BatchSize)
            {
                break;
            }
        }

        if (total > 0)
        {
            AllotmentsReleased(logger, total);
        }
    }

    [LoggerMessage(
        EventId = 1200,
        Level = LogLevel.Information,
        Message = "Allotment release job started. Interval {IntervalSeconds}s.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds);

    [LoggerMessage(
        EventId = 1201,
        Level = LogLevel.Information,
        Message = "Released {Count} allotments' unsold units back to their shared pools.")]
    private static partial void AllotmentsReleased(ILogger logger, int count);

    [LoggerMessage(
        EventId = 1202,
        Level = LogLevel.Error,
        Message = "Allotment release failed. Unsold units stay reserved until the next pass.")]
    private static partial void JobFailed(ILogger logger, Exception exception);
}
