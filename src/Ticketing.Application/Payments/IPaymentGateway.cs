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

/// <summary>A hosted payment page created at the provider (ADR 0032).</summary>
/// <param name="ProviderRef">
/// The provider's identifier for the <em>payment</em>, not for the page. A hosted session creates a
/// payment intent of its own, and it is that reference which is stored, so the webhook, the
/// reconciler, refunds and the settlement comparison all go on working without knowing which
/// surface collected the money.
/// </param>
/// <param name="RedirectUrl">
/// Where to send the shopper. It is the only thing that reaches the browser, and it is the
/// provider's own page: no card field exists on any origin of ours (invariant 6).
/// </param>
/// <param name="Status">The payment's status as created.</param>
public sealed record CheckoutSessionResult(
    string ProviderRef,
    string RedirectUrl,
    PaymentStatus Status);

/// <summary>Where the provider sends a shopper back to (ADR 0032 decision 4).</summary>
/// <param name="SuccessUrl">Where the shopper lands once they have paid.</param>
/// <param name="CancelUrl">Where the shopper lands if they abandon the provider's page.</param>
/// <remarks>
/// Both are refused by the application unless their origin is configured, because an unchecked
/// return URL is an open redirect on a payment flow.
/// </remarks>
public sealed record CheckoutReturnUrls(string SuccessUrl, string CancelUrl);

/// <summary>A refund executed at the provider.</summary>
/// <param name="ProviderRefundRef">The provider's identifier for the refund.</param>
/// <param name="Amount">How much was refunded.</param>
public sealed record RefundResult(string ProviderRefundRef, Money Amount);

/// <summary>One movement of money as the provider records it (spec section 12.7).</summary>
/// <param name="ProviderRef">
/// The payment this settlement belongs to, so it can be matched against this system's record.
/// </param>
/// <param name="ProviderTransactionRef">The provider's own id for the movement itself.</param>
/// <param name="Amount">How much moved. Negative for a refund.</param>
/// <param name="IsRefund">Whether this was money going back rather than being taken.</param>
/// <param name="OccurredAt">When the provider says it moved.</param>
public sealed record ProviderSettlement(
    string ProviderRef,
    string ProviderTransactionRef,
    Money Amount,
    bool IsRefund,
    DateTimeOffset OccurredAt);

/// <summary>What a provider webhook turned out to be.</summary>
/// <param name="EventId">The provider's event identifier, used to deduplicate deliveries.</param>
/// <param name="EventType">The provider's event type.</param>
/// <param name="ProviderRef">The payment the event concerns.</param>
/// <param name="Status">What the event says the payment's status now is.</param>
/// <param name="FailureReason">The provider's decline reason, when it failed.</param>
/// <param name="OrderId">
/// The order the payment was created for, when the event says. Used to find the right database.
/// </param>
public sealed record WebhookEvent(
    string EventId,
    string EventType,
    string ProviderRef,
    PaymentStatus Status,
    string? FailureReason,
    Guid? OrderId = null);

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

    /// <summary>Creates a hosted payment page for an order (ADR 0032).</summary>
    /// <param name="order">The order being paid for, with its frozen total.</param>
    /// <param name="returnUrls">Where the provider sends the shopper afterwards.</param>
    /// <param name="idempotencyKey">
    /// The provider's idempotency key. The order id, as <see cref="CreateIntentAsync"/> uses, so a
    /// retried checkout sends the buyer back to the same page rather than opening a second one they
    /// could also pay.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The session, or <see cref="PaymentErrors.ProviderUnavailable"/>.</returns>
    /// <remarks>
    /// Beside <see cref="CreateIntentAsync"/> rather than replacing it: a client that wants to
    /// embed the provider's fields in its own page still needs a client secret, and that is a real
    /// case for a partner's own application. Which surface a caller gets is its choice per
    /// checkout, not a property of the channel — <c>ChannelPaymentMode</c> says who collects the
    /// money, not where the card is typed.
    /// </remarks>
    Task<Result<CheckoutSessionResult>> CreateCheckoutSessionAsync(
        Order order,
        CheckoutReturnUrls returnUrls,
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

    /// <summary>Withdraws an unpaid payment, so it can no longer be paid.</summary>
    /// <param name="providerRef">The provider's identifier for the payment.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The payment's status afterwards, or <see cref="PaymentErrors.ProviderUnavailable"/>.
    /// <see cref="PaymentStatus.Failed"/> means it is withdrawn.
    /// </returns>
    /// <remarks>
    /// The buyer may pay at the same moment, and then there is nothing to withdraw. That is
    /// reported as <see cref="PaymentStatus.Succeeded"/> rather than as an error, because the
    /// caller has to act on the money.
    /// </remarks>
    Task<Result<PaymentStatus>> CancelIntentAsync(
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

    /// <summary>
    /// Lists the provider's own record of money moved in a window (spec section 12.7).
    /// </summary>
    /// <param name="from">Start of the window, inclusive.</param>
    /// <param name="to">End of the window, exclusive.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// What the provider says happened, or <see cref="PaymentErrors.ProviderUnavailable"/>.
    /// </returns>
    /// <remarks>
    /// The daily reconciliation's first check, and the only place anything treats the provider
    /// rather than this database as the source of truth about money that has already moved.
    /// <c>GetStatusAsync</c> cannot answer it: that asks about a payment this system already
    /// knows exists, and the exception worth finding is the transaction it does not.
    ///
    /// Unavailability is reported, never guessed at. A provider that cannot be reached must
    /// produce no exceptions at all rather than an "everything is missing" list, which is the
    /// same reasoning the M4 reconciler uses when it changes nothing instead of guessing.
    /// </remarks>
    Task<Result<IReadOnlyList<ProviderSettlement>>> ListSettlementsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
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
