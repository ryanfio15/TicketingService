using Ticketing.Domain.Common;

namespace Ticketing.Domain.Orders;

/// <summary>Lifecycle of an <see cref="Order"/> (docs/design/phase1.md section 9).</summary>
/// <remarks>
/// Only the transitions spec section 9 lists are legal, and <see cref="Order"/> enforces them.
/// An illegal transition is a 409, never a silent no-op: an order that quietly refused to move is
/// indistinguishable from one that moved, and the difference is somebody's money.
/// </remarks>
public enum OrderStatus
{
    /// <summary>Created, awaiting payment. Its holds are still protecting the inventory.</summary>
    PendingPayment = 1,

    /// <summary>Paid. Inventory converted from held to sold, tickets issued.</summary>
    Confirmed = 2,

    /// <summary>Some of it refunded.</summary>
    PartiallyRefunded = 3,

    /// <summary>All of it refunded.</summary>
    Refunded = 4,

    /// <summary>Cancelled after confirmation.</summary>
    Cancelled = 5,

    /// <summary>Abandoned before payment. The holds lapsed and the inventory went back.</summary>
    Expired = 6,

    /// <summary>
    /// Paid after the holds had gone, and the inventory could not be retaken, so it was refunded
    /// automatically.
    /// </summary>
    /// <remarks>
    /// Spec section 9's late-webhook case. Its own state rather than plain Refunded, because the
    /// buyer did everything right and needs telling something different: not "your refund is
    /// processed" but "we could not seat you, here is your money back".
    /// </remarks>
    RefundedUnavailable = 7,
}

/// <summary>
/// A purchase, with its prices frozen at checkout (docs/design/phase1.md section 9).
/// </summary>
/// <remarks>
/// <para>
/// <strong>Prices are frozen here and never recomputed</strong> (CLAUDE.md invariant 4). Each
/// line carries the breakdown the pricing engine produced at checkout, stored as JSON, and every
/// refund works from those figures. A rule edited next week must not change what this buyer owes,
/// and a refund computed from today's rules would hand back a different amount than was taken.
/// </para>
/// <para>
/// Orders are never hard-deleted (invariant 8). Everything that happens to one is a state change
/// plus an audit row.
/// </para>
/// </remarks>
public sealed class Order : AggregateRoot
{
    private readonly List<OrderLine> _lines = [];

    private Order(
        Guid id,
        Guid organizationId,
        Guid cartId,
        Guid? channelId,
        string? customerReference,
        string currency,
        decimal total,
        DateTimeOffset createdAt) : base(id)
    {
        OrganizationId = organizationId;
        CartId = cartId;
        ChannelId = channelId;
        CustomerReference = customerReference;
        Currency = currency;
        Total = total;
        CreatedAt = createdAt;
        Status = OrderStatus.PendingPayment;
    }

    private Order()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The cart this order came from.</summary>
    public Guid CartId { get; private set; }

    /// <summary>The channel that sold it, or null for a direct sale.</summary>
    public Guid? ChannelId { get; private set; }

    /// <summary>An opaque buyer reference.</summary>
    public string? CustomerReference { get; private set; }

    /// <summary>Currency of every amount on the order.</summary>
    public string Currency { get; private set; } = string.Empty;

    /// <summary>The frozen total. The sum of the lines' frozen totals.</summary>
    public decimal Total { get; private set; }

    /// <summary>How much has been refunded so far.</summary>
    public decimal RefundedAmount { get; private set; }

    /// <summary>Current lifecycle state.</summary>
    public OrderStatus Status { get; private set; }

    /// <summary>When the order was created, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When it was confirmed, in UTC, if it has been.</summary>
    public DateTimeOffset? ConfirmedAt { get; private set; }

    /// <summary>
    /// Whether the tax on this order needs a human to look at it.
    /// </summary>
    /// <remarks>
    /// Set when the tax service was unreachable and the order was priced from configured rates
    /// instead (ADR 0005). It is a <em>finance</em> flag and nothing more: it does not gate
    /// issuance, fulfilment or redemption, because withholding tickets would turn a vendor's
    /// outage into a customer-facing one. A reconciliation report selects on it.
    /// </remarks>
    public bool RequiresTaxReview { get; private set; }

    /// <summary>The frozen lines.</summary>
    public IReadOnlyCollection<OrderLine> Lines => _lines;

    /// <summary>Creates an order from a priced cart.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="cartId">The cart being checked out. Must not be empty.</param>
    /// <param name="channelId">The selling channel, or null.</param>
    /// <param name="customerReference">Optional opaque buyer reference.</param>
    /// <param name="currency">Currency of every amount.</param>
    /// <param name="lines">The frozen lines. At least one.</param>
    /// <param name="createdAt">When the order is created.</param>
    /// <param name="requiresTaxReview">Whether tax came from a fallback and needs review.</param>
    /// <returns>The order, or a validation error.</returns>
    public static Result<Order> Create(
        Guid organizationId,
        Guid cartId,
        Guid? channelId,
        string? customerReference,
        string? currency,
        IReadOnlyList<OrderLine> lines,
        DateTimeOffset createdAt,
        bool requiresTaxReview = false)
    {
        ArgumentNullException.ThrowIfNull(lines);

        if (organizationId == Guid.Empty || cartId == Guid.Empty)
        {
            return Result<Order>.Failure(OrderErrors.Incomplete);
        }

        // Qualified because this type's own Currency property shadows the type name here.
        if (Common.Currency.FromCode(currency).IsFailure)
        {
            return Result<Order>.Failure(OrderErrors.Incomplete);
        }

        if (lines.Count == 0)
        {
            return Result<Order>.Failure(OrderErrors.NoLines);
        }

        var total = 0m;
        foreach (var line in lines)
        {
            total += line.LineTotal;
        }

        if (total < 0m)
        {
            return Result<Order>.Failure(OrderErrors.TotalNegative);
        }

        var order = new Order(
            RoutedId.CreateBeside(cartId),
            organizationId,
            cartId,
            channelId,
            customerReference?.Trim(),
            currency!.Trim().ToUpperInvariant(),
            total,
            createdAt.ToUniversalTime())
        {
            RequiresTaxReview = requiresTaxReview,
        };

        order._lines.AddRange(lines);

        return Result<Order>.Success(order);
    }

    /// <summary>Appends lines from an applied exchange (spec section 11 step 4).</summary>
    /// <param name="lines">The new frozen lines.</param>
    /// <param name="additionalTotal">What the exchange added to the order total.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// Spec section 11 adds the replacement lines to the *same* order rather than creating a new
    /// one, which is what keeps a buyer's history in one place and lets the
    /// <c>ExchangedFromTicketId</c> chain be followed without hopping between orders. The total
    /// moves by the difference, not by the replacement value: the surrendered tickets were
    /// already paid for.
    /// </remarks>
    public Result AddExchangedLines(IReadOnlyList<OrderLine> lines, decimal additionalTotal)
    {
        if (lines is not { Count: > 0 })
        {
            return Result.Failure(OrderErrors.NoLines);
        }

        if (Total + additionalTotal < 0m)
        {
            return Result.Failure(OrderErrors.TotalNegative);
        }

        _lines.AddRange(lines);
        Total += additionalTotal;

        return Result.Success();
    }

    /// <summary>Confirms the order after payment succeeded.</summary>
    /// <param name="confirmedAt">When payment succeeded.</param>
    /// <returns>Success, or <see cref="OrderErrors.InvalidState"/>.</returns>
    /// <remarks>
    /// Idempotent for an already-confirmed order, because a payment provider may deliver the same
    /// webhook twice and the second delivery must not be an error the provider keeps retrying.
    /// </remarks>
    public Result Confirm(DateTimeOffset confirmedAt)
    {
        if (Status == OrderStatus.Confirmed)
        {
            return Result.Success();
        }

        if (Status != OrderStatus.PendingPayment)
        {
            return Result.Failure(OrderErrors.InvalidState);
        }

        Status = OrderStatus.Confirmed;
        ConfirmedAt = confirmedAt.ToUniversalTime();

        return Result.Success();
    }

    /// <summary>Marks an unpaid order as abandoned once its holds have gone.</summary>
    /// <returns>Success, or <see cref="OrderErrors.InvalidState"/>.</returns>
    public Result Expire()
    {
        if (Status == OrderStatus.Expired)
        {
            return Result.Success();
        }

        return Status == OrderStatus.PendingPayment
            ? Transition(OrderStatus.Expired)
            : Result.Failure(OrderErrors.InvalidState);
    }

    /// <summary>
    /// Records that payment arrived after the inventory had gone and could not be retaken.
    /// </summary>
    /// <returns>Success, or <see cref="OrderErrors.InvalidState"/>.</returns>
    /// <remarks>
    /// Spec section 9: "Never oversell to keep a payment." Reachable from
    /// <see cref="OrderStatus.PendingPayment"/> and from <see cref="OrderStatus.Expired"/>,
    /// because the sweep may already have expired the order by the time the late webhook lands.
    /// </remarks>
    public Result MarkRefundedUnavailable()
    {
        if (Status == OrderStatus.RefundedUnavailable)
        {
            return Result.Success();
        }

        return Status is OrderStatus.PendingPayment or OrderStatus.Expired
            ? Transition(OrderStatus.RefundedUnavailable)
            : Result.Failure(OrderErrors.InvalidState);
    }

    /// <summary>Records a refund against the frozen total.</summary>
    /// <param name="amount">How much was refunded. Must be positive.</param>
    /// <returns>Success, or a validation or state error.</returns>
    /// <remarks>
    /// Works from <see cref="Total"/>, which is frozen, so a rule edited after the sale cannot
    /// change what may be refunded (invariant 4). Refunding the last penny moves the order to
    /// <see cref="OrderStatus.Refunded"/>; anything less leaves it partially refunded.
    /// </remarks>
    public Result Refund(decimal amount)
    {
        var refundable = CheckRefundable(amount);
        if (refundable.IsFailure)
        {
            return refundable;
        }

        RefundedAmount += amount;
        Status = RefundedAmount == Total ? OrderStatus.Refunded : OrderStatus.PartiallyRefunded;

        return Result.Success();
    }

    /// <summary>Whether an amount can be returned, without returning it.</summary>
    /// <param name="amount">What would go back.</param>
    /// <returns>Success, or what <see cref="Refund"/> would answer.</returns>
    public Result CheckRefundable(decimal amount)
    {
        if (amount <= 0m)
        {
            return Result.Failure(OrderErrors.RefundAmountInvalid);
        }

        if (Status is not (OrderStatus.Confirmed or OrderStatus.PartiallyRefunded))
        {
            return Result.Failure(OrderErrors.InvalidState);
        }

        return RefundedAmount + amount > Total
            ? Result.Failure(OrderErrors.RefundExceedsTotal)
            : Result.Success();
    }

    /// <summary>Cancels a confirmed order.</summary>
    /// <returns>Success, or <see cref="OrderErrors.InvalidState"/>.</returns>
    public Result Cancel()
    {
        if (Status == OrderStatus.Cancelled)
        {
            return Result.Success();
        }

        return Status is OrderStatus.Confirmed or OrderStatus.PartiallyRefunded
            ? Transition(OrderStatus.Cancelled)
            : Result.Failure(OrderErrors.InvalidState);
    }

    /// <summary>Flags the order as needing a finance review of its tax.</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result FlagForTaxReview()
    {
        RequiresTaxReview = true;

        return Result.Success();
    }

    /// <summary>Clears the tax review flag once finance has checked it.</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result ClearTaxReview()
    {
        RequiresTaxReview = false;

        return Result.Success();
    }

    private Result Transition(OrderStatus next)
    {
        Status = next;

        return Result.Success();
    }
}

/// <summary>Error codes raised by <see cref="Order"/>.</summary>
public static class OrderErrors
{
    /// <summary>A required field was missing or malformed.</summary>
    public static readonly Error Incomplete = new(
        "ORDER_INCOMPLETE",
        "An order requires an organization, a cart and a valid currency.");

    /// <summary>The order had no lines.</summary>
    public static readonly Error NoLines = new(
        "ORDER_NO_LINES",
        "An order must have at least one line.");

    /// <summary>The frozen total came out negative.</summary>
    public static readonly Error TotalNegative = new(
        "ORDER_TOTAL_NEGATIVE",
        "An order total must not be negative.");

    /// <summary>The transition is not one the state machine allows.</summary>
    public static readonly Error InvalidState = new(
        "ORDER_INVALID_STATE",
        "That operation is not allowed from the order's current state.");

    /// <summary>A refund amount was zero or negative.</summary>
    public static readonly Error RefundAmountInvalid = new(
        "ORDER_REFUND_AMOUNT_INVALID",
        "A refund amount must be greater than zero.");

    /// <summary>The refund would exceed what was paid.</summary>
    public static readonly Error RefundExceedsTotal = new(
        "ORDER_REFUND_EXCEEDS_TOTAL",
        "Refunds may not exceed the order total.");

    /// <summary>No order with that id exists in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "ORDER_NOT_FOUND",
        "No order with that id exists.");

    /// <summary>The prices moved between the quote and checkout.</summary>
    public static readonly Error PriceChanged = new(
        "PRICE_CHANGED",
        "The price changed since this cart was priced. Re-read the cart and try again.");

    /// <summary>A hold backing the cart was no longer active at checkout.</summary>
    public static readonly Error HoldLapsed = new(
        "ORDER_HOLD_LAPSED",
        "A hold protecting this cart has lapsed. Add the items again.");
}
