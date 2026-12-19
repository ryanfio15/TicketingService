using Microsoft.Extensions.Options;
using Ticketing.Application.Orders;

namespace Ticketing.Worker.Orders;

/// <summary>
/// Runs the order reconciler on a timer (docs/design/phase1.md section 9).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own context.</param>
/// <param name="options">Grace period, interval and batch size.</param>
/// <param name="timeProvider">The clock the timer runs on.</param>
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
    ILogger<OrderReconcilerJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;

        JobStarted(logger, settings.IntervalSeconds, settings.PendingGraceMinutes);

        using var timer = new PeriodicTimer(
            TimeSpan.FromSeconds(settings.IntervalSeconds),
            timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var reconciler = scope.ServiceProvider.GetRequiredService<OrderReconciler>();

                var result = await reconciler
                    .ReconcileAsync(
                        TimeSpan.FromMinutes(settings.PendingGraceMinutes),
                        settings.BatchSize,
                        stoppingToken)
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
