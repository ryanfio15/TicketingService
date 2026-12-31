using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Contracts;

/// <summary>One frozen order line.</summary>
/// <param name="Id">Identity.</param>
/// <param name="SlotId">The slot bought.</param>
/// <param name="TicketTypeId">The admission category.</param>
/// <param name="Quantity">How many units.</param>
/// <param name="UnitPrice">The frozen unit price.</param>
/// <param name="LineTotal">The frozen line total.</param>
/// <param name="Breakdown">What each pricing stage contributed, as frozen at checkout.</param>
public sealed record OrderLineResponse(
    Guid Id,
    Guid SlotId,
    Guid TicketTypeId,
    int Quantity,
    MoneyDto UnitPrice,
    MoneyDto LineTotal,
    IReadOnlyList<PriceComponentResponse> Breakdown);

/// <summary>An order.</summary>
/// <param name="Id">Identity.</param>
/// <param name="Status">Where it is in the pipeline.</param>
/// <param name="Lines">Its frozen lines.</param>
/// <param name="Total">The frozen total.</param>
/// <param name="RefundedAmount">How much has been refunded.</param>
/// <param name="RequiresTaxReview">
/// Whether its tax came from a fallback and awaits a finance review. Does not affect fulfilment:
/// the tickets are issued either way (ADR 0005).
/// </param>
/// <param name="CreatedAt">When it was created, in UTC.</param>
/// <param name="ConfirmedAt">When payment succeeded, in UTC, if it has.</param>
/// <param name="Payment">Its payment, if an intent has been created.</param>
/// <param name="ETag">Concurrency token.</param>
public sealed record OrderResponse(
    Guid Id,
    OrderStatus Status,
    IReadOnlyList<OrderLineResponse> Lines,
    MoneyDto Total,
    MoneyDto RefundedAmount,
    bool RequiresTaxReview,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConfirmedAt,
    OrderPaymentResponse? Payment,
    string ETag);

/// <summary>An order's payment, as far as this API knows.</summary>
/// <param name="Provider">Which provider holds the money.</param>
/// <param name="Status">Its status.</param>
/// <param name="Amount">The amount.</param>
/// <param name="FailureReason">The provider's decline reason, if it declined.</param>
/// <remarks>
/// No card details, ever (invariant 6). Only a reference, an amount and a status are stored.
/// </remarks>
public sealed record OrderPaymentResponse(
    string Provider,
    PaymentStatus Status,
    MoneyDto Amount,
    string? FailureReason);

/// <summary>Request to check a cart out (ADR 0032).</summary>
/// <param name="SuccessUrl">Where the provider should send the shopper once they have paid.</param>
/// <param name="CancelUrl">Where to send them if they abandon the provider's page.</param>
/// <remarks>
/// <para>
/// The whole body is optional, and so is every field in it. Sending nothing asks for the original
/// shape — a client secret for a caller that collects the card in the provider's fields embedded in
/// its own page.
/// </para>
/// <para>
/// Sending both URLs asks instead for a <strong>hosted</strong> payment page, and the answer
/// carries <see cref="CheckoutResponse.RedirectUrl"/> to send the shopper to. Both are required
/// together, because a shopper who abandons a hosted page with nowhere to be sent back to is
/// stranded at the provider. Each is refused with <c>422 PAYMENT_RETURN_URL_NOT_ALLOWED</c> unless
/// its origin is configured for this deployment: a return URL taken on trust is an open redirect on
/// a payment flow.
/// </para>
/// </remarks>
public sealed record CheckoutRequest(string? SuccessUrl = null, string? CancelUrl = null)
{
    /// <summary>Whether this asks for a hosted payment page rather than a client secret.</summary>
    public bool WantsHostedPage =>
        !string.IsNullOrWhiteSpace(SuccessUrl) || !string.IsNullOrWhiteSpace(CancelUrl);
}

/// <summary>The result of checking out a cart.</summary>
/// <param name="Order">The created order, in <c>PendingPayment</c> unless it was free.</param>
/// <param name="ClientSecret">
/// The token the client app hands the provider's hosted fields to collect the card. Null for a
/// zero-total order, which confirms without a payment (spec section 9), and null when a hosted
/// page was asked for instead.
/// </param>
/// <param name="RedirectUrl">
/// The provider's own payment page to send the shopper to, when <c>CheckoutRequest</c> asked for
/// one. Null otherwise. No card field exists on any origin of ours (invariant 6, ADR 0032).
/// </param>
/// <remarks>
/// Returned with <c>202 Accepted</c>, because the purchase is not finished: the buyer still has to
/// pay, and confirmation arrives by webhook. Exactly one of the two tokens is ever set, and for a
/// free order neither is.
/// </remarks>
public sealed record CheckoutResponse(
    OrderResponse Order,
    string? ClientSecret,
    string? RedirectUrl = null);
