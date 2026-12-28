using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Ticketing.Application.Reconciliation;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Worker.Reconciliation;

/// <summary>
/// The daily reconciliation, and the stuck-refund sweep that runs more often
/// (spec sections 12.7 and 13).
/// </summary>
/// <param name="shards">The databases to work on.</param>
/// <param name="options">Interval and window.</param>
/// <param name="timeProvider">The clock the timer runs on.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// Two cadences in one job, because the two things it does have genuinely different urgency. The
/// payments and inventory comparisons are a daily audit: running them every few minutes would
/// query the provider constantly to re-derive an answer that changes once a day. The stuck-refund
/// sweep is a buyer waiting for money that did not move, so it runs on the short interval.
/// </remarks>
internal sealed partial class DailyReconciliationJob(
    ShardScopes shards,
    IOptions<ReconciliationOptions> options,
    TimeProvider timeProvider,
    ILogger<DailyReconciliationJob> logger) : LockedJobService(shards, timeProvider)
{
    private readonly ConcurrentDictionary<string, DateOnly> _lastFullRun = new();

    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() =>
        JobStarted(logger, options.Value.IntervalSeconds, options.Value.DailyRunHourUtc);

    /// <inheritdoc />
    protected override void OnPassFailed(ShardScope shard, Exception exception) =>
        PassFailed(logger, shard.Name, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(
        ShardScope shard,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var now = Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        await using var scope = shard.CreateAsyncScope();
        var reconciliation = scope.ServiceProvider.GetRequiredService<ReconciliationService>();

        // Always: a buyer whose refund never reached the provider is waiting on money.
        var refunds = await reconciliation
            .RetryStuckRefundsAsync(cancellationToken)
            .ConfigureAwait(false);

        if (refunds.Found > 0)
        {
            StuckRefundsSwept(logger, refunds.Found, refunds.Completed, refunds.StillStuck);
        }

        if (now.Hour != settings.DailyRunHourUtc || _lastFullRun.GetValueOrDefault(shard.Name) == today)
        {
            return;
        }

        // The provider reports one total for the whole system, so it is compared once, against every
        // shard's records together.
        if (shard.IsControl)
        {
            await CheckPaymentsAsync(reconciliation, now, cancellationToken).ConfigureAwait(false);
        }

        var drifts = await reconciliation
            .ReconcileInventoryAsync(cancellationToken)
            .ConfigureAwait(false);

        _lastFullRun[shard.Name] = today;

        if (drifts > 0)
        {
            // Always a bug: the counter and the tickets are written in one transaction, so a
            // difference means some path bypassed one of them.
            InventoryDriftFound(logger, drifts);
        }
    }

    private async Task CheckPaymentsAsync(
        ReconciliationService reconciliation,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The window closes an hour before the run rather than at "now", so a payment settling
        // while the comparison runs is not read as missing. It is picked up by the next day's
        // window instead, which is the right answer for an audit that has to be trusted.
        var to = now.AddHours(-1);
        var from = to.AddDays(-options.Value.WindowDays);

        var payments = await reconciliation
            .ReconcilePaymentsAsync(from, to, cancellationToken)
            .ConfigureAwait(false);

        if (!payments.Ran)
        {
            // Nothing was flagged and nothing was resolved. Said out loud, because a silent
            // skipped audit looks exactly like a clean one.
            PaymentCheckSkipped(logger);
        }
        else if (payments.MissingAtProvider + payments.ExtraAtProvider + payments.AmountMismatches > 0)
        {
            PaymentExceptions(
                logger,
                payments.MissingAtProvider,
                payments.ExtraAtProvider,
                payments.AmountMismatches);
        }
    }

    [LoggerMessage(
        EventId = 1700,
        Level = LogLevel.Information,
        Message = "Reconciliation started. Interval {IntervalSeconds}s, daily run at {Hour}:00 UTC.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds, int hour);

    [LoggerMessage(
        EventId = 1701,
        Level = LogLevel.Information,
        Message = "Swept {Found} stuck refunds: {Completed} completed, {StillStuck} still owed.")]
    private static partial void StuckRefundsSwept(
        ILogger logger,
        int found,
        int completed,
        int stillStuck);

    [LoggerMessage(
        EventId = 1702,
        Level = LogLevel.Warning,
        Message = "Payment reconciliation could not run: the provider was unreachable. "
            + "No exceptions were raised or resolved.")]
    private static partial void PaymentCheckSkipped(ILogger logger);

    [LoggerMessage(
        EventId = 1703,
        Level = LogLevel.Warning,
        Message = "Payment reconciliation: {Missing} missing at provider, {Extra} extra, "
            + "{Mismatched} amount mismatches.")]
    private static partial void PaymentExceptions(
        ILogger logger,
        int missing,
        int extra,
        int mismatched);

    [LoggerMessage(
        EventId = 1704,
        Level = LogLevel.Error,
        Message = "{Count} inventory pools disagree with their issued admissions. This is a bug.")]
    private static partial void InventoryDriftFound(ILogger logger, int count);

    [LoggerMessage(
        EventId = 1705,
        Level = LogLevel.Error,
        Message = "Shard {Shard}: Reconciliation pass failed. Nothing was changed and the next pass retries.")]
    private static partial void PassFailed(
        ILogger logger,
        string shard,
        Exception exception);
}
