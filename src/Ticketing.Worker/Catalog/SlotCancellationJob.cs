using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Slots;

namespace Ticketing.Worker.Catalog;

/// <summary>
/// Voids tickets and refunds orders for cancelled slots, in batches (spec section 11).
/// </summary>
/// <param name="services">Scope factory, so each batch gets its own context and transaction.</param>
/// <param name="options">Interval and batch size.</param>
/// <param name="timeProvider">The clock the timer runs on.</param>
/// <param name="jobLock">Keeps the job to one worker instance at a time.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// The admin API cancels the slot itself, synchronously, so nothing more can be sold for it. This
/// job does the part that cannot be done inside a request: a sold-out slot carries thousands of
/// admissions and as many provider calls, and one transaction across all of them would fail at
/// the first refusal with no record of what had already succeeded.
/// </para>
/// <para>
/// Each batch is its own scope. A failure takes down one batch; the admissions it did not reach
/// are still <c>Issued</c>, so the next pass picks them up exactly where this one stopped —
/// progress is the tickets' own status rather than a counter this loop has to keep.
/// </para>
/// </remarks>
internal sealed partial class SlotCancellationJob(
    IServiceScopeFactory services,
    IOptions<SlotCancellationOptions> options,
    TimeProvider timeProvider,
    IJobLock jobLock,
    ILogger<SlotCancellationJob> logger) : LockedJobService(jobLock, timeProvider)
{
    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() =>
        JobStarted(logger, options.Value.IntervalSeconds, options.Value.BatchSize);

    /// <inheritdoc />
    protected override void OnPassFailed(Exception exception) => JobFailed(logger, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        for (var pass = 0; pass < settings.MaxBatchesPerTick; pass++)
        {
            await using var scope = services.CreateAsyncScope();
            var processor = scope.ServiceProvider
                .GetRequiredService<SlotCancellationProcessor>();

            var batch = await processor
                .ProcessOneAsync(settings.BatchSize, cancellationToken)
                .ConfigureAwait(false);

            if (!batch.DidWork)
            {
                return;
            }

            BatchProcessed(
                logger,
                batch.SlotId,
                batch.Voided,
                batch.RefundedOrders,
                batch.FailedRefunds);

            if (batch.FailedRefunds > 0)
            {
                // Spec section 11: the tickets stay invalid because money is owed, not tickets.
                // Logged at warning because somebody in finance has to act on it.
                RefundsRefused(logger, batch.FailedRefunds, batch.SlotId);
            }

            if (batch.Finished)
            {
                CancellationCompleted(logger, batch.SlotId);
            }
        }
    }

    [LoggerMessage(
        EventId = 1600,
        Level = LogLevel.Information,
        Message = "Slot cancellation job started. Interval {IntervalSeconds}s, batch {BatchSize}.")]
    private static partial void JobStarted(ILogger logger, int intervalSeconds, int batchSize);

    [LoggerMessage(
        EventId = 1601,
        Level = LogLevel.Information,
        Message = "Slot {SlotId}: voided {Voided} tickets, refunded {RefundedOrders} orders, "
            + "{FailedRefunds} refunds refused.")]
    private static partial void BatchProcessed(
        ILogger logger,
        Guid slotId,
        int voided,
        int refundedOrders,
        int failedRefunds);

    [LoggerMessage(
        EventId = 1602,
        Level = LogLevel.Error,
        Message = "Slot cancellation batch failed. Unvoided tickets are retried on the next pass.")]
    private static partial void JobFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 1603,
        Level = LogLevel.Warning,
        Message = "{FailedRefunds} refunds for slot {SlotId} were refused by the provider and are "
            + "in the finance queue. The tickets stay void.")]
    private static partial void RefundsRefused(ILogger logger, int failedRefunds, Guid slotId);

    [LoggerMessage(
        EventId = 1604,
        Level = LogLevel.Information,
        Message = "Slot {SlotId} cancellation clean-up is complete.")]
    private static partial void CancellationCompleted(ILogger logger, Guid slotId);
}
