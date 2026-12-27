using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Payments;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Application.Orders;

/// <summary>
/// Moves refunded money at the provider: steps two and three of spec section 11 (ADR 0015).
/// </summary>
/// <param name="payments">What was taken for the order.</param>
/// <param name="refunds">Refund persistence, for a payment returned unused.</param>
/// <param name="gateway">The payment provider.</param>
/// <param name="auditLog">Sensitive actions are audited (invariant 9).</param>
/// <param name="unitOfWork">Commits each step.</param>
/// <param name="timeProvider">Clock.</param>
public sealed class RefundSettlement(
    IPaymentRepository payments,
    IRefundRepository refunds,
    IPaymentGateway gateway,
    IAuditLog auditLog,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Sends a refund, and puts it in the finance queue if the provider refuses.</summary>
    /// <param name="refund">The refund. Must already be committed as <c>Pending</c>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    public async Task SettleAsync(Refund refund, CancellationToken cancellationToken)
    {
        var sent = await SendAsync(refund, cancellationToken).ConfigureAwait(false);

        if (sent.IsFailure)
        {
            refund.Fail(sent.Error.Message);
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Sends a refund, leaving it <c>Pending</c> if the provider refuses.</summary>
    /// <param name="refund">The refund. Must already be committed as <c>Pending</c>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Success once all of it has been returned, or the provider's error.</returns>
    /// <remarks>
    /// Safe to repeat: the split between payments is committed before the first call, parts already
    /// returned are skipped, and each call carries its own idempotency key.
    /// </remarks>
    public async Task<Result> SendAsync(Refund refund, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refund);

        var taken = await payments
            .ListTakenAsync(refund.OrderId, cancellationToken)
            .ConfigureAwait(false);

        if (taken.Count == 0)
        {
            // A zero-total or OnAccount order never had a provider payment. Spec section 11:
            // no gateway is called and the credit appears in reconciliation instead.
            refund.Succeed(timeProvider.GetUtcNow());
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return Result.Success();
        }

        if (refund.Payments.Count == 0)
        {
            if (taken.Sum(p => p.Amount - p.RefundedAmount) < refund.Amount)
            {
                return Result.Failure(PaymentErrors.RefundExceedsPayment);
            }

            Split(refund, taken);
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        var currency = Currency.FromCode(refund.Currency).Value;

        foreach (var part in refund.Payments.Where(p => p.SettledAt is null).ToList())
        {
            var payment = taken.Single(p => p.Id == part.PaymentId);

            // The original sale keeps the refund's bare id, the key used before refunds could be
            // split, so a retry of an older refund is still recognised.
            var key = payment.Purpose == PaymentPurpose.OrderCheckout
                ? refund.Id.ToString()
                : $"{refund.Id}-{payment.Id}";

            var result = await gateway
                .RefundAsync(
                    payment.ProviderRef, Money.Of(part.Amount, currency), key, cancellationToken)
                .ConfigureAwait(false);

            if (result.IsFailure)
            {
                return Result.Failure(result.Error);
            }

            var now = timeProvider.GetUtcNow();
            part.Settle(now);
            payment.Refund(part.Amount);

            if (refund.Payments.All(p => p.SettledAt is not null))
            {
                refund.Succeed(now);
            }

            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return Result.Success();
    }

    /// <summary>
    /// Returns the whole of a payment that arrived too late to be used, and stages its record.
    /// </summary>
    /// <param name="payment">The payment. Must be marked succeeded.</param>
    /// <param name="idempotencyKey">Provider key, the same on every attempt.</param>
    /// <param name="reason">Why it could not be used.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The staged refund, or the provider's error with nothing staged.</returns>
    /// <remarks>
    /// The caller commits. The provider is called first here, because the events that lead here are
    /// redelivered until they are handled, so a refusal is simply tried again.
    /// </remarks>
    public async Task<Result<Refund>> ReturnUnusedAsync(
        Payment payment,
        string idempotencyKey,
        string reason,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payment);

        const string actor = "late-payment";
        var now = timeProvider.GetUtcNow();

        var refund = Refund.Record(
            payment.OrganizationId,
            payment.OrderId,
            reason,
            payment.Amount,
            fee: 0m,
            payment.Currency,
            actor,
            now);

        if (refund.IsFailure)
        {
            return refund;
        }

        var returned = await gateway
            .RefundAsync(
                payment.ProviderRef,
                Money.Of(payment.Amount, Currency.FromCode(payment.Currency).Value),
                idempotencyKey,
                cancellationToken)
            .ConfigureAwait(false);

        if (returned.IsFailure)
        {
            return Result<Refund>.Failure(returned.Error);
        }

        refund.Value.DrawFrom(payment.Id, payment.Amount);
        refund.Value.Payments.Single().Settle(now);
        refund.Value.Succeed(now);
        payment.Refund(payment.Amount);
        refunds.Add(refund.Value);

        auditLog.RecordFor(
            payment.OrganizationId,
            actor,
            nameof(Refund),
            refund.Value.Id.ToString(),
            "Refunded",
            after: $$"""
                {"refundId":"{{refund.Value.Id}}","orderId":"{{payment.OrderId}}","amount":{{payment.Amount.ToString(CultureInfo.InvariantCulture)}},"currency":"{{payment.Currency}}","status":"{{refund.Value.Status}}"}
                """);

        return refund;
    }

    /// <summary>Takes the refund from the original sale first, then from top-ups in order.</summary>
    private static void Split(Refund refund, IReadOnlyList<Payment> taken)
    {
        var left = refund.Amount;

        foreach (var payment in taken)
        {
            var part = Math.Min(left, payment.Amount - payment.RefundedAmount);
            if (part > 0m)
            {
                refund.DrawFrom(payment.Id, part);
                left -= part;
            }
        }
    }
}
