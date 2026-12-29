using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;
using Ticketing.Application.Payments;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Application.Orders;

/// <summary>What one pass over unfinished exchanges did.</summary>
/// <param name="Examined">How many were looked at.</param>
/// <param name="Settled">How many had been paid, and were applied or refunded.</param>
/// <param name="Abandoned">How many were given up as never paid.</param>
public sealed record ExchangeReconciliationResult(int Examined, int Settled, int Abandoned);

/// <summary>
/// Finishes exchanges whose top-up notification never arrived, as <see cref="OrderReconciler"/>
/// does for orders (docs/design/phase1.md sections 9 and 11).
/// </summary>
/// <param name="exchanges">Exchange persistence.</param>
/// <param name="payments">Payment persistence.</param>
/// <param name="exchangeService">Applies a paid exchange, or returns the money.</param>
/// <param name="holds">Releases an abandoned exchange's units.</param>
/// <param name="gateway">The provider, asked what really happened.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class ExchangeReconciler(
    IExchangeRepository exchanges,
    IPaymentRepository payments,
    ExchangeService exchangeService,
    EventHolds holds,
    IPaymentGateway gateway,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>How long an exchange may stay unpaid before it is given up.</summary>
    /// <remarks>
    /// Well past the hold on the new units. Without a limit, abandoned exchanges would fill every
    /// batch and the paid ones behind them would never be reached. Paying later is still safe: the
    /// webhook returns the money.
    /// </remarks>
    public static readonly TimeSpan AbandonedAfter = TimeSpan.FromHours(1);

    /// <summary>Examines exchanges left awaiting payment longer than a grace period.</summary>
    /// <param name="pendingFor">How long one may wait before the provider is asked.</param>
    /// <param name="batchSize">Most to examine in one pass.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the pass did.</returns>
    public async Task<ExchangeReconciliationResult> ReconcileAsync(
        TimeSpan pendingFor,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        var stale = await exchanges
            .ListStaleAwaitingPaymentAsync(now - pendingFor, batchSize, cancellationToken)
            .ConfigureAwait(false);

        var settled = 0;
        var abandoned = 0;

        foreach (var exchange in stale)
        {
            var topUp = await payments
                .GetTopUpAsync(exchange.Id, cancellationToken)
                .ConfigureAwait(false);

            if (topUp is not null)
            {
                var status = await gateway
                    .GetStatusAsync(topUp.ProviderRef, cancellationToken)
                    .ConfigureAwait(false);

                if (status.IsFailure)
                {
                    // Not known, so nothing is assumed. The next pass asks again.
                    continue;
                }

                if (status.Value == PaymentStatus.Succeeded)
                {
                    var result = await exchangeService
                        .SettleTopUpAsync(exchange, topUp, cancellationToken)
                        .ConfigureAwait(false);

                    if (result is { IsSuccess: true, Value: true })
                    {
                        settled++;
                    }

                    continue;
                }
            }

            if (now - exchange.CreatedAt >= AbandonedAfter
                && await AbandonAsync(exchange, cancellationToken).ConfigureAwait(false))
            {
                abandoned++;
            }
        }

        return new ExchangeReconciliationResult(stale.Count, settled, abandoned);
    }

    private async Task<bool> AbandonAsync(Exchange exchange, CancellationToken cancellationToken)
    {
        await holds
            .TryReleaseAsync(
                exchange.TargetSlotId, exchange.HoldId, exchange.OrganizationId, cancellationToken)
            .ConfigureAwait(false);

        exchange.Cancel("The top-up was never paid.");

        return await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
