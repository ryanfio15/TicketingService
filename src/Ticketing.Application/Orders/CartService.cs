using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Channels;
using Ticketing.Application.Common;
using Ticketing.Application.Inventory;
using Ticketing.Application.Pricing;
using Ticketing.Application.Sharding;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>
/// Shopping carts: opening one, and adding or removing the lines that hold inventory
/// (docs/design/phase1.md section 9).
/// </summary>
/// <param name="carts">Cart persistence.</param>
/// <param name="channelGuard">The Channels module's answer to whether this channel may sell.</param>
/// <param name="inventory">Hold placement and release.</param>
/// <param name="quotes">Pricing, so a line can show a price when it is added.</param>
/// <param name="slots">Checks the slot a cart is opened for.</param>
/// <param name="router">Says which events are on the cart's database.</param>
/// <param name="shards">Reaches the others.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="tenantContext">The organization and channel the caller acts for.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class CartService(
    ICartRepository carts,
    IChannelGuard channelGuard,
    InventoryService inventory,
    QuoteService quotes,
    ISlotRepository slots,
    IShardRouter router,
    IShardRunner shards,
    IUnitOfWork unitOfWork,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Opens a cart for the caller.</summary>
    /// <param name="request">The optional buyer reference.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The empty cart.</returns>
    public async Task<Result<CartResponse>> CreateAsync(
        CreateCartRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Suspending a channel rejects new carts immediately (spec section 8). This is the only
        // place that check belongs: later steps act on a cart that already holds inventory, and
        // refusing them would strand units and possibly a payment to no benefit.
        var policy = await channelGuard
            .ForNewCartAsync(
                tenantContext.OrganizationId,
                tenantContext.ChannelId,
                cancellationToken)
            .ConfigureAwait(false);

        if (policy.IsFailure)
        {
            return Result<CartResponse>.Failure(policy.Error);
        }

        // The cart's id is made from the slot's, so a made-up slot would put the cart in a slice that
        // does not exist.
        if (request.SlotId is { } slotId
            && await slots.GetAsync(slotId, cancellationToken).ConfigureAwait(false) is null)
        {
            return Result<CartResponse>.Failure(SlotErrors.NotFound);
        }

        var cart = Cart.Open(
            tenantContext.OrganizationId,
            // From the token. A cart that could choose its channel could be priced at a partner's
            // net rate and then checked out as a direct sale.
            tenantContext.ChannelId,
            request.CustomerReference,
            timeProvider.GetUtcNow(),
            request.SlotId);

        if (cart.IsFailure)
        {
            return Result<CartResponse>.Failure(cart.Error);
        }

        carts.Add(cart.Value);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<CartResponse>.Success(ToResponse(cart.Value));
    }

    /// <summary>Reads a cart.</summary>
    /// <param name="id">The cart id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The cart, or <see cref="CartErrors.NotFound"/>.</returns>
    public async Task<Result<CartResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var cart = await carts.GetAsync(id, cancellationToken).ConfigureAwait(false);

        return cart is null
            ? Result<CartResponse>.Failure(CartErrors.NotFound)
            : Result<CartResponse>.Success(ToResponse(cart));
    }

    /// <summary>Adds a line, placing a hold on the units.</summary>
    /// <param name="cartId">The cart.</param>
    /// <param name="request">The slot, ticket type and quantity.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated cart, or an inventory, pricing or state error.</returns>
    /// <remarks>
    /// <para>
    /// The hold is placed first and the cart row written second. If the write failed after the
    /// hold succeeded, the hold is orphaned and the sweep returns its units within fifteen
    /// seconds — a small, self-healing loss. The other order would be worse: a cart line
    /// referencing a hold that was never placed looks to every later step like protected
    /// inventory that nothing is actually protecting.
    /// </para>
    /// <para>
    /// The price is quoted for display only. Checkout prices the whole basket again, so nothing
    /// downstream trusts the figure stored here.
    /// </para>
    /// </remarks>
    public async Task<Result<CartResponse>> AddItemAsync(
        Guid cartId,
        AddCartItemRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var cart = await carts.GetAsync(cartId, cancellationToken).ConfigureAwait(false);
        if (cart is null)
        {
            return Result<CartResponse>.Failure(CartErrors.NotFound);
        }

        if (cart.Status != CartStatus.Open)
        {
            return Result<CartResponse>.Failure(CartErrors.NotOpen);
        }

        // The channel's per-order cap, checked against the basket this line would make rather
        // than against the line alone, and from the cart's own channel rather than the caller's
        // claim: the cart bound its channel when it opened, and that is what it will be checked
        // out on. The catalogue and sales-window checks live on the hold path, where the slot is
        // known.
        var policy = await channelGuard
            .ResolveAsync(cart.OrganizationId, cart.ChannelId, cancellationToken)
            .ConfigureAwait(false);

        if (policy.IsFailure)
        {
            return Result<CartResponse>.Failure(policy.Error);
        }

        var basketAfterAdd = cart.Items.Sum(item => item.Quantity) + request.Quantity;

        var withinLimit = channelGuard.WithinOrderLimit(policy.Value, basketAfterAdd);
        if (withinLimit.IsFailure)
        {
            return Result<CartResponse>.Failure(withinLimit.Error);
        }

        // Priced before the hold, so a basket that cannot be priced never takes inventory out of
        // circulation. An unpriced ticket type is a configuration fault, and holding units for it
        // would withhold them from buyers who could actually be charged.
        var quote = await quotes
            .QuoteAsync(
                new QuoteRequest(
                    [new QuoteLineRequest(request.SlotId, request.TicketTypeId, request.Quantity)],
                    CustomerReference: cart.CustomerReference),
                cancellationToken)
            .ConfigureAwait(false);

        if (quote.IsFailure)
        {
            return Result<CartResponse>.Failure(quote.Error);
        }

        // On the event's own database, which need not be the cart's. An order for both is put together
        // after it is paid (ADR 0019).
        var hold = await NearEventAsync(
                request.SlotId,
                (there, token) => there.PlaceHoldAsync(
                    request.SlotId, new PlaceHoldRequest(request.TicketTypeId, request.Quantity), token),
                cancellationToken)
            .ConfigureAwait(false);

        if (hold.IsFailure)
        {
            return Result<CartResponse>.Failure(hold.Error);
        }

        var line = quote.Value.Lines[0];

        var added = cart.AddItem(
            request.SlotId,
            request.TicketTypeId,
            request.Quantity,
            hold.Value.Id,
            decimal.Parse(line.UnitPrice.Amount, System.Globalization.CultureInfo.InvariantCulture),
            line.UnitPrice.Currency);

        if (added.IsFailure)
        {
            // The cart refused the line after the units were taken, so give them straight back
            // rather than leaving the sweep to notice in fifteen seconds.
            await ReleaseAsync(request.SlotId, hold.Value.Id, cancellationToken).ConfigureAwait(false);

            return Result<CartResponse>.Failure(added.Error);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<CartResponse>.Success(ToResponse(cart));
    }

    /// <summary>Removes a line, releasing its hold.</summary>
    /// <param name="cartId">The cart.</param>
    /// <param name="itemId">The line to remove.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated cart, or a not-found or state error.</returns>
    /// <remarks>
    /// The row is removed first and the hold released second. A released hold with the line still
    /// present would show the buyer inventory they no longer have; an orphaned hold the other way
    /// round costs at most one sweep interval.
    /// </remarks>
    public async Task<Result<CartResponse>> RemoveItemAsync(
        Guid cartId,
        Guid itemId,
        CancellationToken cancellationToken)
    {
        var cart = await carts.GetAsync(cartId, cancellationToken).ConfigureAwait(false);
        if (cart is null)
        {
            return Result<CartResponse>.Failure(CartErrors.NotFound);
        }

        var removed = cart.RemoveItem(itemId);
        if (removed.IsFailure)
        {
            return Result<CartResponse>.Failure(removed.Error);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await ReleaseAsync(removed.Value.SlotId, removed.Value.HoldId, cancellationToken).ConfigureAwait(false);

        return Result<CartResponse>.Success(ToResponse(cart));
    }

    /// <summary>Gives a hold back, or leaves it to expire when its database cannot be reached.</summary>
    private async Task ReleaseAsync(Guid slotId, Guid holdId, CancellationToken cancellationToken)
    {
        try
        {
            await NearEventAsync(
                    slotId, (there, token) => there.ReleaseHoldAsync(holdId, token), cancellationToken)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The cart is already saved, and the hold expires by itself.
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
        }
    }

    private async Task<T> NearEventAsync<T>(
        Guid slotId,
        Func<InventoryService, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken) =>
        await router.IsHereAsync(slotId, cancellationToken).ConfigureAwait(false)
            ? await work(inventory, cancellationToken).ConfigureAwait(false)
            : await shards.RunNearAsync(slotId, work, cancellationToken).ConfigureAwait(false);

    private static CartResponse ToResponse(Cart cart)
    {
        var items = cart.Items
            .Select(item => new CartItemResponse(
                item.Id,
                item.SlotId,
                item.TicketTypeId,
                item.Quantity,
                item.HoldId,
                new MoneyDto(
                    item.QuotedUnitAmount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                    item.QuotedCurrency)))
            .ToList();

        var currency = cart.Items.Count > 0 ? cart.Items.First().QuotedCurrency : "USD";
        var total = cart.Items.Sum(item => item.QuotedUnitAmount * item.Quantity);

        return new CartResponse(
            cart.Id,
            cart.Status,
            cart.ChannelId,
            items,
            new MoneyDto(
                total.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                currency),
            cart.OrderId,
            ETag.Format(cart.RowVersion));
    }
}
