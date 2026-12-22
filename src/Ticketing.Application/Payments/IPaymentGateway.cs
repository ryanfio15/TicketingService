using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Application.Payments;

/// <summary>An intent created at the provider.</summary>
/// <param name="ProviderRef">The provider's identifier for the payment.</param>
/// <param name="ClientSecret">
/// The token the client app gives the provider's hosted fields. It is the one piece of this that
/// reaches the browser, and it authorises paying <em>this</em> intent and nothing else.
/// </param>
/// <param name="Status">The intent's status as created.</param>
public sealed record PaymentIntentResult(
    string ProviderRef,
    string ClientSecret,
    PaymentStatus Status);

/// <summary>A refund executed at the provider.</summary>
/// <param name="ProviderRefundRef">The provider's identifier for the refund.</param>
/// <param name="Amount">How much was refunded.</param>
public sealed record RefundResult(string ProviderRefundRef, Money Amount);

/// <summary>What a provider webhook turned out to be.</summary>
/// <param name="EventId">The provider's event identifier, used to deduplicate deliveries.</param>
/// <param name="EventType">The provider's event type.</param>
/// <param name="ProviderRef">The payment the event concerns.</param>
/// <param name="Status">What the event says the payment's status now is.</param>
/// <param name="FailureReason">The provider's decline reason, when it failed.</param>
public sealed record WebhookEvent(
    string EventId,
    string EventType,
    string ProviderRef,
    PaymentStatus Status,
    string? FailureReason);

/// <summary>
/// The payment provider boundary (docs/design/phase1.md section 9).
/// </summary>
/// <remarks>
/// <para>
/// <strong>No card data crosses this interface</strong> (CLAUDE.md invariant 6). The client
/// collects the card in the provider's hosted fields using the client secret; this API only ever
/// sees references, amounts and statuses, which is what keeps PCI scope at SAQ A.
/// </para>
/// <para>
/// Every mutating method takes an idempotency key, because none of them can join a database
/// transaction. A retried <c>CreateIntentAsync</c> must return the same intent rather than create
/// a second one the buyer could also pay.
/// </para>
/// <para>
/// Headers reach <see cref="VerifyAndParseWebhook"/> as a plain dictionary rather than ASP.NET's
/// <c>IHeaderDictionary</c>, which is how spec section 9 writes it. The Application layer must not
/// reference ASP.NET — dependencies point inward — and a signature check needs nothing from the
/// framework type beyond the header values.
/// </para>
/// </remarks>
public interface IPaymentGateway
{
    /// <summary>Which provider this adapter talks to, e.g. <c>stripe</c>.</summary>
    string Provider { get; }

    /// <summary>Creates a payment intent for an order.</summary>
    /// <param name="order">The order being paid for, with its frozen total.</param>
    /// <param name="idempotencyKey">
    /// The provider's idempotency key. Spec section 9 uses the order id, so a retry returns the
    /// same intent and the buyer cannot be charged twice for one order.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The intent, or <see cref="PaymentErrors.ProviderUnavailable"/>.</returns>
    Task<Result<PaymentIntentResult>> CreateIntentAsync(
        Order order,
        string idempotencyKey,
        CancellationToken cancellationToken);

    /// <summary>Creates an intent for an amount that is not an order total.</summary>
    /// <param name="organizationId">The tenant, for provider metadata.</param>
    /// <param name="orderId">The order the money belongs to, for provider metadata.</param>
    /// <param name="amount">What to collect.</param>
    /// <param name="idempotencyKey">
    /// The caller's key, so a retried request reuses one intent rather than asking the buyer to
    /// pay twice. An exchange passes its own id.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The intent, or a provider failure.</returns>
    /// <remarks>
    /// Separate from <see cref="CreateIntentAsync"/> because that one takes its amount from the
    /// order's frozen total, which is right for checkout and wrong for an exchange: the buyer owes
    /// the difference, not the price of the replacement admissions. Passing a doctored order to
    /// reuse the first method would mean lying to the domain to satisfy a gateway.
    /// </remarks>
    Task<Result<PaymentIntentResult>> CreateTopUpIntentAsync(
        Guid organizationId,
        Guid orderId,
        Money amount,
        string idempotencyKey,
        CancellationToken cancellationToken);

    /// <summary>Asks the provider what a payment's status actually is.</summary>
    /// <param name="providerRef">The provider's identifier for the payment.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The status, or <see cref="PaymentErrors.ProviderUnavailable"/>.</returns>
    /// <remarks>
    /// The reconciler's question. When a webhook never arrives, this is how the API finds out what
    /// really happened rather than leaving an order pending forever (spec section 9).
    /// </remarks>
    Task<Result<PaymentStatus>> GetStatusAsync(
        string providerRef,
        CancellationToken cancellationToken);

    /// <summary>Refunds some or all of a payment.</summary>
    /// <param name="providerRef">The provider's identifier for the payment.</param>
    /// <param name="amount">How much to refund.</param>
    /// <param name="idempotencyKey">The provider's idempotency key.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The refund, or <see cref="PaymentErrors.ProviderUnavailable"/>.</returns>
    Task<Result<RefundResult>> RefundAsync(
        string providerRef,
        Money amount,
        string idempotencyKey,
        CancellationToken cancellationToken);

    /// <summary>Verifies a webhook's signature and parses it.</summary>
    /// <param name="body">The raw request body, exactly as received.</param>
    /// <param name="headers">The request headers, including the signature.</param>
    /// <returns>
    /// The event, or <see cref="PaymentErrors.WebhookSignatureInvalid"/>.
    /// </returns>
    /// <remarks>
    /// The body must be the raw bytes as received: providers sign the exact payload, so anything
    /// that re-serialises it — including a round trip through a JSON parser — invalidates the
    /// signature. Verification is not optional. Without it, anyone who learns the endpoint can
    /// confirm their own order for free.
    /// </remarks>
    Result<WebhookEvent> VerifyAndParseWebhook(
        string body,
        IReadOnlyDictionary<string, string> headers);
}
