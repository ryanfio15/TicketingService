using System.ComponentModel.DataAnnotations;
using Ticketing.Domain.Orders;

namespace Ticketing.Contracts;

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
