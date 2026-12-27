using Ticketing.Application.Abstractions;
using Ticketing.Application.Payments;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>
/// Sends a recorded refund to the provider: steps two and three of spec section 11.
/// </summary>
/// <param name="payments">Payment lookup, for the provider reference.</param>
/// <param name="gateway">The payment provider.</param>
/// <param name="unitOfWork">Commits the outcome.</param>
/// <param name="timeProvider">Clock.</param>
public sealed class RefundSettlement(
    IPaymentRepository payments,
    IPaymentGateway gateway,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Asks the provider for the money and records what it said.</summary>
    /// <param name="refund">The refund. Must already be committed as <c>Pending</c>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <remarks>
    /// Never throws for a refusal: the refund becomes <c>Failed</c> and waits in the finance queue.
    /// </remarks>
    public async Task SettleAsync(Refund refund, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refund);

        var payment = await payments
            .GetByOrderAsync(refund.OrderId, cancellationToken)
            .ConfigureAwait(false);

        if (payment is null)
        {
            // A zero-total or OnAccount order never had a provider payment. Spec section 11:
            // no gateway is called and the credit appears in reconciliation instead.
            refund.Succeed(timeProvider.GetUtcNow());
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return;
        }

        var money = Money.Of(refund.Amount, Currency.FromCode(refund.Currency).Value);

        var result = await gateway
            // The refund's own id, so retrying this step refunds once however many times it runs.
            .RefundAsync(payment.ProviderRef, money, refund.Id.ToString(), cancellationToken)
            .ConfigureAwait(false);

        if (result.IsFailure)
        {
            refund.Fail(result.Error.Message);
        }
        else
        {
            refund.Succeed(timeProvider.GetUtcNow());
            payment.Refund(refund.Amount);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
