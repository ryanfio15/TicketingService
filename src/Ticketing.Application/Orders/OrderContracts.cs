using System.ComponentModel.DataAnnotations;
using Ticketing.Application.Common;
using Ticketing.Application.Pricing;
using Ticketing.Contracts;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Application.Orders;

/// <summary>Request to open a cart.</summary>
/// <param name="CustomerReference">
/// An opaque buyer reference, for per-customer limits and support lookups. Optional.
/// </param>
/// <param name="SlotId">
/// The slot the buyer is about to add. Optional, but send it: the order is then kept with that event,
/// which makes paying for it faster when events are spread over several databases.
/// </param>
/// <remarks>
/// The channel is not here: it is bound from the caller's token, so a cart cannot be opened on
/// another channel's behalf (invariant 7).
/// </remarks>
public sealed record CreateCartRequest(string? CustomerReference = null, Guid? SlotId = null);

/// <summary>Request to add a line to a cart, which places a hold.</summary>
/// <param name="SlotId">The slot.</param>
/// <param name="TicketTypeId">The admission category.</param>
/// <param name="Quantity">How many units.</param>
public sealed record AddCartItemRequest(
    [Required] Guid SlotId,
    [Required] Guid TicketTypeId,
    [Range(1, 100)] int Quantity);

/// <summary>A line in a cart.</summary>
/// <param name="Id">Identity, used to remove it.</param>
/// <param name="SlotId">The slot.</param>
/// <param name="TicketTypeId">The admission category.</param>
/// <param name="Quantity">How many units.</param>
/// <param name="HoldId">The hold protecting the units.</param>
/// <param name="QuotedUnitPrice">Price per unit when the line was added. Display only.</param>
public sealed record CartItemResponse(
    Guid Id,
    Guid SlotId,
    Guid TicketTypeId,
    int Quantity,
    Guid HoldId,
    MoneyDto QuotedUnitPrice);

/// <summary>A cart.</summary>
/// <param name="Id">Identity.</param>
/// <param name="Status">Open, CheckedOut or Expired.</param>
/// <param name="ChannelId">The channel it sells through, or null for a direct sale.</param>
/// <param name="Items">Its lines.</param>
/// <param name="QuotedTotal">The sum of the lines' quoted totals. Display only.</param>
/// <param name="OrderId">The order it became, once checked out.</param>
/// <param name="ETag">Concurrency token.</param>
/// <remarks>
/// Every amount here is a quote, not a promise. Checkout prices the basket again and refuses with
/// <c>409 PRICE_CHANGED</c> if the total has moved (spec section 9).
/// </remarks>
public sealed record CartResponse(
    Guid Id,
    CartStatus Status,
    Guid? ChannelId,
    IReadOnlyList<CartItemResponse> Items,
    MoneyDto QuotedTotal,
    Guid? OrderId,
    string ETag);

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

/// <summary>The result of checking out a cart.</summary>
/// <param name="Order">The created order, in <c>PendingPayment</c> unless it was free.</param>
/// <param name="ClientSecret">
/// The token the client app hands the provider's hosted fields to collect the card. Null for a
/// zero-total order, which confirms without a payment (spec section 9).
/// </param>
/// <remarks>
/// Returned with <c>202 Accepted</c>, because the purchase is not finished: the buyer still has to
/// pay, and confirmation arrives by webhook.
/// </remarks>
public sealed record CheckoutResponse(OrderResponse Order, string? ClientSecret);
