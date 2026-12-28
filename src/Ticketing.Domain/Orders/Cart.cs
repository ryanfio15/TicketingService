using Ticketing.Domain.Common;

namespace Ticketing.Domain.Orders;

/// <summary>Lifecycle of a <see cref="Cart"/>.</summary>
public enum CartStatus
{
    /// <summary>Accepting items. Its holds are protecting inventory.</summary>
    Open = 1,

    /// <summary>Turned into an order. No further changes.</summary>
    CheckedOut = 2,

    /// <summary>Its holds lapsed before checkout. The inventory went back.</summary>
    Expired = 3,
}

/// <summary>
/// One line of a cart: a quantity of a ticket type, with the hold protecting it
/// (docs/design/phase1.md section 9).
/// </summary>
/// <remarks>
/// The quoted price is kept for display only. Checkout prices the basket again and refuses with
/// <c>409 PRICE_CHANGED</c> if the total has moved, so nothing downstream trusts this figure — it
/// exists so the cart can be shown without re-running the pricing engine on every read.
/// </remarks>
public sealed class CartItem
{
    private CartItem(
        Guid id,
        Guid slotId,
        Guid ticketTypeId,
        int quantity,
        Guid holdId,
        decimal quotedUnitAmount,
        string quotedCurrency)
    {
        Id = id;
        SlotId = slotId;
        TicketTypeId = ticketTypeId;
        Quantity = quantity;
        HoldId = holdId;
        QuotedUnitAmount = quotedUnitAmount;
        QuotedCurrency = quotedCurrency;
    }

    private CartItem()
    {
    }

    /// <summary>Identity, unique within the cart.</summary>
    public Guid Id { get; private set; }

    /// <summary>The slot being bought.</summary>
    public Guid SlotId { get; private set; }

    /// <summary>The admission category.</summary>
    public Guid TicketTypeId { get; private set; }

    /// <summary>How many units.</summary>
    public int Quantity { get; private set; }

    /// <summary>The hold protecting these units.</summary>
    public Guid HoldId { get; private set; }

    /// <summary>Quoted price per unit when the item was added. Display only.</summary>
    public decimal QuotedUnitAmount { get; private set; }

    /// <summary>Currency of the quoted price.</summary>
    public string QuotedCurrency { get; private set; } = string.Empty;

    /// <summary>Creates an item for units already held.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="ticketTypeId">The admission category.</param>
    /// <param name="quantity">Units held.</param>
    /// <param name="holdId">The hold protecting them.</param>
    /// <param name="quotedUnitAmount">Quoted price per unit.</param>
    /// <param name="quotedCurrency">Currency of the quoted price.</param>
    /// <returns>The item.</returns>
    internal static CartItem Create(
        Guid slotId,
        Guid ticketTypeId,
        int quantity,
        Guid holdId,
        decimal quotedUnitAmount,
        string quotedCurrency) =>
        new(RoutedId.CreateBeside(slotId), slotId, ticketTypeId, quantity, holdId, quotedUnitAmount, quotedCurrency);
}

/// <summary>
/// A buyer's basket, holding inventory until they check out or give up
/// (docs/design/phase1.md section 9).
/// </summary>
/// <remarks>
/// <para>
/// A cart exists to own holds. Spec section 9: "the cart lives as long as its holds" — there is no
/// separate cart expiry timer, because a cart whose holds have lapsed is protecting nothing and a
/// cart whose holds are live must not be collected.
/// </para>
/// <para>
/// The channel is bound at creation from the caller's token and never changes. A cart that could
/// switch channel could be priced at a partner's net rate and then checked out as a direct sale.
/// </para>
/// </remarks>
public sealed class Cart : AggregateRoot
{
    private readonly List<CartItem> _items = [];

    private Cart(
        Guid id,
        Guid organizationId,
        Guid? channelId,
        string? customerReference,
        DateTimeOffset createdAt) : base(id)
    {
        OrganizationId = organizationId;
        ChannelId = channelId;
        CustomerReference = customerReference;
        CreatedAt = createdAt;
        Status = CartStatus.Open;
    }

    private Cart()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The channel this cart sells through, or null for a direct sale.</summary>
    public Guid? ChannelId { get; private set; }

    /// <summary>An opaque buyer reference, for per-customer limits and support lookups.</summary>
    public string? CustomerReference { get; private set; }

    /// <summary>Current lifecycle state.</summary>
    public CartStatus Status { get; private set; }

    /// <summary>When the cart was created, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>The order this cart became, once checked out.</summary>
    public Guid? OrderId { get; private set; }

    /// <summary>The items in the cart.</summary>
    public IReadOnlyCollection<CartItem> Items => _items;

    /// <summary>Opens a cart for a buyer.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="channelId">The caller's channel, from the token, or null for a direct sale.</param>
    /// <param name="customerReference">Optional opaque buyer reference.</param>
    /// <param name="createdAt">When the cart is opened.</param>
    /// <param name="openedForSlotId">
    /// The slot the buyer is about to add, or null when unknown. The cart, and the order it becomes,
    /// live in the same slice of the data as this slot.
    /// </param>
    /// <returns>The cart, or a validation error.</returns>
    public static Result<Cart> Open(
        Guid organizationId,
        Guid? channelId,
        string? customerReference,
        DateTimeOffset createdAt,
        Guid? openedForSlotId = null)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<Cart>.Failure(CartErrors.OrganizationRequired);
        }

        var trimmed = customerReference?.Trim();
        if (trimmed is { Length: > 200 })
        {
            return Result<Cart>.Failure(CartErrors.CustomerReferenceInvalid);
        }

        return Result<Cart>.Success(new Cart(
            openedForSlotId is { } slotId ? RoutedId.CreateBeside(slotId) : NewId(),
            organizationId,
            channelId,
            string.IsNullOrEmpty(trimmed) ? null : trimmed,
            createdAt.ToUniversalTime()));
    }

    /// <summary>Adds a line for units that have already been held.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="ticketTypeId">The admission category.</param>
    /// <param name="quantity">Units held.</param>
    /// <param name="holdId">The hold protecting them.</param>
    /// <param name="quotedUnitAmount">Quoted price per unit, for display.</param>
    /// <param name="quotedCurrency">Currency of the quoted price.</param>
    /// <returns>The new item, or a state error.</returns>
    /// <remarks>
    /// The hold is placed before this is called, not by it. Taking inventory is a conditional SQL
    /// statement that can fail under contention, and an aggregate method that could fail for
    /// reasons it cannot see would be lying about what it owns.
    /// </remarks>
    public Result<CartItem> AddItem(
        Guid slotId,
        Guid ticketTypeId,
        int quantity,
        Guid holdId,
        decimal quotedUnitAmount,
        string quotedCurrency)
    {
        if (Status != CartStatus.Open)
        {
            return Result<CartItem>.Failure(CartErrors.NotOpen);
        }

        if (_items.Count >= MaxItems)
        {
            return Result<CartItem>.Failure(CartErrors.TooManyItems);
        }

        var item = CartItem.Create(
            slotId, ticketTypeId, quantity, holdId, quotedUnitAmount, quotedCurrency);

        _items.Add(item);

        return Result<CartItem>.Success(item);
    }

    /// <summary>Removes a line.</summary>
    /// <param name="itemId">The item to remove.</param>
    /// <returns>The removed item, so its hold can be released, or a not-found error.</returns>
    /// <remarks>
    /// Returns the item rather than void because the caller has to release the hold it owned.
    /// Releasing inside here would mean the aggregate reaching for a repository.
    /// </remarks>
    public Result<CartItem> RemoveItem(Guid itemId)
    {
        if (Status != CartStatus.Open)
        {
            return Result<CartItem>.Failure(CartErrors.NotOpen);
        }

        var item = _items.FirstOrDefault(i => i.Id == itemId);
        if (item is null)
        {
            return Result<CartItem>.Failure(CartErrors.ItemNotFound);
        }

        _items.Remove(item);

        return Result<CartItem>.Success(item);
    }

    /// <summary>Marks the cart as having become an order.</summary>
    /// <param name="orderId">The order it became.</param>
    /// <returns>Success, or a state error.</returns>
    /// <remarks>
    /// Guarded so one cart cannot produce two orders. A client retrying checkout gets the stored
    /// response from its idempotency key; a client retrying with a *different* key would
    /// otherwise check the same held units out twice.
    /// </remarks>
    public Result CheckOut(Guid orderId)
    {
        if (Status != CartStatus.Open)
        {
            return Result.Failure(CartErrors.NotOpen);
        }

        if (_items.Count == 0)
        {
            return Result.Failure(CartErrors.Empty);
        }

        Status = CartStatus.CheckedOut;
        OrderId = orderId;

        return Result.Success();
    }

    /// <summary>Marks the cart as lapsed because its holds went.</summary>
    /// <returns>Success. Idempotent for an already-expired cart.</returns>
    public Result Expire()
    {
        if (Status == CartStatus.CheckedOut)
        {
            return Result.Failure(CartErrors.NotOpen);
        }

        Status = CartStatus.Expired;

        return Result.Success();
    }

    /// <summary>Most lines one cart may hold.</summary>
    /// <remarks>
    /// A cap because every line holds inventory. Without one, a script could open a cart and hold
    /// a whole venue's capacity a line at a time without ever paying.
    /// </remarks>
    public const int MaxItems = 50;
}

/// <summary>Error codes raised by <see cref="Cart"/>.</summary>
public static class CartErrors
{
    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "CART_ORGANIZATION_REQUIRED",
        "A cart must belong to an organization.");

    /// <summary>The customer reference was too long to store.</summary>
    public static readonly Error CustomerReferenceInvalid = new(
        "CART_CUSTOMER_REFERENCE_INVALID",
        "Customer reference must be at most 200 characters.");

    /// <summary>The cart has already been checked out or has expired.</summary>
    public static readonly Error NotOpen = new(
        "CART_NOT_OPEN",
        "That cart is no longer open.");

    /// <summary>No item with that id is in the cart.</summary>
    public static readonly Error ItemNotFound = new(
        "CART_ITEM_NOT_FOUND",
        "No item with that id is in this cart.");

    /// <summary>The slot's stock is in a different database from the cart.</summary>
    public static readonly Error SlotElsewhere = new(
        "CART_SLOT_ELSEWHERE",
        "That slot cannot be added to this cart. Open another cart, giving this slot's id.");

    /// <summary>The cart has no items to check out.</summary>
    public static readonly Error Empty = new(
        "CART_EMPTY",
        "A cart must have at least one item to check out.");

    /// <summary>The cart already holds as many lines as it may.</summary>
    public static readonly Error TooManyItems = new(
        "CART_TOO_MANY_ITEMS",
        "A cart may hold at most 50 lines.");

    /// <summary>No cart with that id exists in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "CART_NOT_FOUND",
        "No cart with that id exists.");
}
