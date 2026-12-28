using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Orders;

namespace Ticketing.Worker.Orders;

/// <summary>
/// Runs the order and exchange reconcilers on a timer (docs/design/phase1.md section 9).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own context.</param>
/// <param name="options">Grace period, interval and batch size.</param>
/// <param name="timeProvider">The clock the timer runs on.</param>
/// <param name="jobLock">Keeps the job to one worker instance at a time.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// The answer to "the webhook never arrived" and "the instance crashed mid-step". Without it an
/// order can sit <c>PendingPayment</c> forever, holding inventory nobody can buy, for a payment
/// that may well have succeeded.
/// </remarks>
internal sealed partial class OrderReconcilerJob(
    IServiceScopeFactory services,
    IOptions<OrderReconcilerOptions> options,
    TimeProvider timeProvider,
    IJobLock jobLock,
    ILogger<OrderReconcilerJob> logger) : LockedJobService(jobLock, timeProvider)
{
    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() =>
        JobStarted(logger, options.Value.IntervalSeconds, options.Value.PendingGraceMinutes);

    /// <inheritdoc />
    protected override void OnPassFailed(Exception exception) => PassFailed(logger, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;

        await using var scope = services.CreateAsyncScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<OrderReconciler>();

        var result = await reconciler
            .ReconcileAsync(
                TimeSpan.FromMinutes(settings.PendingGraceMinutes),
                settings.BatchSize,
                settings.MaxBatchesPerPass,
                cancellationToken)
            .ConfigureAwait(false);

        if (result.Examined > 0)
        {
            PassCompleted(
                logger,
                result.Examined,
                result.Confirmed,
                result.Expired,
                result.Unavailable);
        }

        // Its own scope, so nothing left over from the orders is saved with an exchange.
        await using var exchangeScope = services.CreateAsyncScope();

        var exchanges = await exchangeScope.ServiceProvider
            .GetRequiredService<ExchangeReconciler>()
            .ReconcileAsync(
                TimeSpan.FromMinutes(settings.PendingGraceMinutes),
                settings.BatchSize,
                cancellationToken)
            .ConfigureAwait(false);

        if (exchanges.Examined > 0)
        {
            ExchangesCompleted(
                logger, exchanges.Examined, exchanges.Settled, exchanges.Abandoned);
        }
    }

    [LoggerMessage(
        EventId = 1503,
        Level = LogLevel.Information,
        Message = "Reconciled {Examined} unfinished exchanges: {Settled} paid, {Abandoned} abandoned.")]
    private static partial void ExchangesCompleted(
        ILogger logger,
        int examined,
        int settled,
        int abandoned);

    [LoggerMessage(
        EventId = 1500,
        Level = LogLevel.Information,
        Message = "Order reconciler started. Interval {IntervalSeconds}s, grace {GraceMinutes}m.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds, int graceMinutes);

    [LoggerMessage(
        EventId = 1501,
        Level = LogLevel.Information,
        Message = "Reconciled {Examined} stale orders: {Confirmed} confirmed, {Expired} expired, {Unavailable} refunded as unavailable.")]
    private static partial void PassCompleted(
        ILogger logger,
        int examined,
        int confirmed,
        int expired,
        int unavailable);

    [LoggerMessage(
        EventId = 1502,
        Level = LogLevel.Error,
        Message = "Order reconciliation pass failed. Stale orders stay pending until the next pass.")]
    private static partial void PassFailed(ILogger logger, Exception exception);
}
