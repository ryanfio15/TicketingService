using Ticketing.Domain.Common;

namespace Ticketing.Domain.Payments;

/// <summary>Lifecycle of a <see cref="Payment"/> (docs/design/phase1.md section 9).</summary>
public enum PaymentStatus
{
    /// <summary>An intent exists at the provider; the buyer has not finished paying.</summary>
    Pending = 1,

    /// <summary>The provider confirmed the money moved.</summary>
    Succeeded = 2,

    /// <summary>The provider declined it. The buyer may retry while the holds last.</summary>
    Failed = 3,

    /// <summary>Refunded in full.</summary>
    Refunded = 4,

    /// <summary>Refunded in part.</summary>
    PartiallyRefunded = 5,
}

/// <summary>
/// The API's record of a payment at an external provider (docs/design/phase1.md section 9).
/// </summary>
/// <remarks>
/// <para>
/// <strong>No card data ever reaches this type</strong> (CLAUDE.md invariant 6). It holds a
/// provider reference, an amount and a status — nothing else. The buyer's card goes straight from
/// the client to the provider's hosted fields, which is what keeps PCI scope at SAQ A.
/// </para>
/// <para>
/// The provider cannot join a database transaction, so this row is the local half of a saga: it
/// records what the API believes, and the reconciler exists to notice when that belief and the
/// provider's disagree.
/// </para>
/// </remarks>
public sealed class Payment : AggregateRoot
{
    private Payment(
        Guid id,
        Guid organizationId,
        Guid orderId,
        string provider,
        string providerRef,
        decimal amount,
        string currency,
        DateTimeOffset createdAt) : base(id)
    {
        OrganizationId = organizationId;
        OrderId = orderId;
        Provider = provider;
        ProviderRef = providerRef;
        Amount = amount;
        Currency = currency;
        CreatedAt = createdAt;
        Status = PaymentStatus.Pending;
    }

    private Payment()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The order being paid for.</summary>
    public Guid OrderId { get; private set; }

    /// <summary>Which provider holds the money, e.g. <c>stripe</c>.</summary>
    public string Provider { get; private set; } = string.Empty;

    /// <summary>The provider's own identifier for this payment.</summary>
    public string ProviderRef { get; private set; } = string.Empty;

    /// <summary>The amount, in the order's currency.</summary>
    public decimal Amount { get; private set; }

    /// <summary>Currency of the amount.</summary>
    public string Currency { get; private set; } = string.Empty;

    /// <summary>How much of it has been refunded.</summary>
    public decimal RefundedAmount { get; private set; }

    /// <summary>Current state.</summary>
    public PaymentStatus Status { get; private set; }

    /// <summary>When the intent was created, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When the provider last told us something, in UTC.</summary>
    public DateTimeOffset? SettledAt { get; private set; }

    /// <summary>Why the provider declined it, if it did.</summary>
    public string? FailureReason { get; private set; }

    /// <summary>What this payment is for.</summary>
    /// <remarks>
    /// A provider webhook arrives knowing only a provider reference, so the handler has to decide
    /// from the row what applying it means. Without this an exchange top-up would be treated as
    /// the original sale and confirm an order that was already confirmed.
    /// </remarks>
    public PaymentPurpose Purpose { get; private set; } = PaymentPurpose.OrderCheckout;

    /// <summary>The exchange this payment tops up, when that is its purpose.</summary>
    public Guid? ExchangeId { get; private set; }

    /// <summary>Marks this payment as an exchange top-up rather than the original sale.</summary>
    /// <param name="exchangeId">The exchange it belongs to.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result ForExchange(Guid exchangeId)
    {
        if (exchangeId == Guid.Empty)
        {
            return Result.Failure(PaymentErrors.Incomplete);
        }

        Purpose = PaymentPurpose.ExchangeTopUp;
        ExchangeId = exchangeId;

        return Result.Success();
    }

    /// <summary>Records an intent created at the provider.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="orderId">The order being paid for. Must not be empty.</param>
    /// <param name="provider">The provider's name.</param>
    /// <param name="providerRef">The provider's identifier for the payment.</param>
    /// <param name="amount">The amount. Must not be negative.</param>
    /// <param name="currency">Currency of the amount.</param>
    /// <param name="createdAt">When the intent was created.</param>
    /// <returns>The payment, or a validation error.</returns>
    public static Result<Payment> Start(
        Guid organizationId,
        Guid orderId,
        string? provider,
        string? providerRef,
        decimal amount,
        string? currency,
        DateTimeOffset createdAt)
    {
        if (organizationId == Guid.Empty || orderId == Guid.Empty)
        {
            return Result<Payment>.Failure(PaymentErrors.Incomplete);
        }

        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(providerRef))
        {
            return Result<Payment>.Failure(PaymentErrors.Incomplete);
        }

        if (amount < 0m)
        {
            return Result<Payment>.Failure(PaymentErrors.AmountInvalid);
        }

        // Qualified because this type's own Currency property shadows the type name here.
        if (Common.Currency.FromCode(currency).IsFailure)
        {
            return Result<Payment>.Failure(PaymentErrors.Incomplete);
        }

        return Result<Payment>.Success(new Payment(
            RoutedId.CreateBeside(orderId),
            organizationId,
            orderId,
            provider.Trim(),
            providerRef.Trim(),
            amount,
            currency!.Trim().ToUpperInvariant(),
            createdAt.ToUniversalTime()));
    }

    /// <summary>Records that the provider confirmed the money moved.</summary>
    /// <param name="settledAt">When the provider says it settled.</param>
    /// <returns>Success, or <see cref="PaymentErrors.InvalidState"/>.</returns>
    /// <remarks>
    /// Idempotent. A provider may deliver the same webhook twice, and the second delivery must not
    /// be an error it keeps retrying.
    /// </remarks>
    public Result Succeed(DateTimeOffset settledAt)
    {
        if (Status == PaymentStatus.Succeeded)
        {
            return Result.Success();
        }

        // Reachable from Failed: a buyer whose card was declined may retry on the same intent.
        if (Status is not (PaymentStatus.Pending or PaymentStatus.Failed))
        {
            return Result.Failure(PaymentErrors.InvalidState);
        }

        Status = PaymentStatus.Succeeded;
        SettledAt = settledAt.ToUniversalTime();
        FailureReason = null;

        return Result.Success();
    }

    /// <summary>Records that the provider declined it.</summary>
    /// <param name="reason">The provider's reason, for support.</param>
    /// <param name="at">When it failed.</param>
    /// <returns>Success, or <see cref="PaymentErrors.InvalidState"/>.</returns>
    public Result Fail(string? reason, DateTimeOffset at)
    {
        if (Status is not (PaymentStatus.Pending or PaymentStatus.Failed))
        {
            return Result.Failure(PaymentErrors.InvalidState);
        }

        Status = PaymentStatus.Failed;
        SettledAt = at.ToUniversalTime();

        var trimmed = reason?.Trim();
        FailureReason = string.IsNullOrEmpty(trimmed)
            ? null
            : trimmed[..Math.Min(trimmed.Length, 500)];

        return Result.Success();
    }

    /// <summary>Records a refund against this payment.</summary>
    /// <param name="amount">How much was refunded. Must be positive.</param>
    /// <returns>Success, or a validation or state error.</returns>
    public Result Refund(decimal amount)
    {
        if (amount <= 0m)
        {
            return Result.Failure(PaymentErrors.AmountInvalid);
        }

        if (Status is not (PaymentStatus.Succeeded or PaymentStatus.PartiallyRefunded))
        {
            return Result.Failure(PaymentErrors.InvalidState);
        }

        if (RefundedAmount + amount > Amount)
        {
            return Result.Failure(PaymentErrors.RefundExceedsPayment);
        }

        RefundedAmount += amount;
        Status = RefundedAmount == Amount
            ? PaymentStatus.Refunded
            : PaymentStatus.PartiallyRefunded;

        return Result.Success();
    }
}

/// <summary>What a payment is collecting (docs/design/phase1.md sections 9 and 11).</summary>
/// <remarks>
/// A provider webhook arrives knowing only a provider reference, so the handler decides from the
/// row what applying it means. Without this an exchange top-up would be read as the original sale
/// and would try to confirm an order that is already confirmed.
/// </remarks>
public enum PaymentPurpose
{
    /// <summary>The original sale.</summary>
    OrderCheckout = 1,

    /// <summary>The difference owed on an exchange.</summary>
    ExchangeTopUp = 2,
}

/// <summary>Error codes raised by <see cref="Payment"/>.</summary>
public static class PaymentErrors
{
    /// <summary>A required field was missing or malformed.</summary>
    public static readonly Error Incomplete = new(
        "PAYMENT_INCOMPLETE",
        "A payment requires an organization, an order, a provider reference and a valid currency.");

    /// <summary>An amount was negative, or a refund amount was not positive.</summary>
    public static readonly Error AmountInvalid = new(
        "PAYMENT_AMOUNT_INVALID",
        "That payment amount is not valid.");

    /// <summary>The transition is not one the state machine allows.</summary>
    public static readonly Error InvalidState = new(
        "PAYMENT_INVALID_STATE",
        "That operation is not allowed from the payment's current state.");

    /// <summary>The refund would exceed what was taken.</summary>
    public static readonly Error RefundExceedsPayment = new(
        "PAYMENT_REFUND_EXCEEDS_PAYMENT",
        "Refunds may not exceed the amount paid.");

    /// <summary>No payment exists for that order.</summary>
    public static readonly Error NotFound = new(
        "PAYMENT_NOT_FOUND",
        "No payment exists for that order.");

    /// <summary>The provider could not be reached, or refused the request.</summary>
    public static readonly Error ProviderUnavailable = new(
        "PAYMENT_PROVIDER_UNAVAILABLE",
        "The payment provider could not be reached. The order is unchanged; try again.");

    /// <summary>A webhook's signature did not verify.</summary>
    public static readonly Error WebhookSignatureInvalid = new(
        "PAYMENT_WEBHOOK_SIGNATURE_INVALID",
        "The webhook signature did not verify.");

    /// <summary>A hosted checkout asked to return to an origin nobody configured (ADR 0032).</summary>
    /// <remarks>
    /// The message names no origin, neither the one asked for nor the ones allowed. A caller that
    /// could read the allowlist back out of refusals would learn where every storefront on this
    /// deployment lives, and the caller's correct response is the same either way: send a return
    /// URL this deployment knows about.
    /// </remarks>
    public static readonly Error ReturnUrlNotAllowed = new(
        "PAYMENT_RETURN_URL_NOT_ALLOWED",
        "That return URL is not configured for this deployment.");
}
