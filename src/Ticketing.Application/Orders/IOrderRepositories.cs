using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;

namespace Ticketing.Application.Orders;

/// <summary>Cart persistence.</summary>
public interface ICartRepository
{
    /// <summary>Stages a new cart for insert.</summary>
    /// <param name="cart">The cart to add.</param>
    void Add(Cart cart);

    /// <summary>Loads a cart with its items, for modification.</summary>
    /// <param name="id">The cart id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked cart, or null when it does not exist in this organization.</returns>
    Task<Cart?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Finds open carts older than a cut-off, across all tenants.</summary>
    /// <param name="createdBefore">Carts created before this are candidates.</param>
    /// <param name="batchSize">Most carts to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Open carts that may have lapsed.</returns>
    /// <remarks>
    /// Cross-tenant, for the abandonment sweep. A cart is only truly abandoned once its holds have
    /// gone, which the sweep confirms per cart rather than assuming from age alone.
    /// </remarks>
    Task<IReadOnlyList<Cart>> ListStaleOpenAsync(
        DateTimeOffset createdBefore,
        int batchSize,
        CancellationToken cancellationToken);
}

/// <summary>Order persistence.</summary>
public interface IOrderRepository
{
    /// <summary>Stages a new order for insert.</summary>
    /// <param name="order">The order to add.</param>
    void Add(Order order);

    /// <summary>
    /// Makes the next save fail if another process changed the order since it was read, even when
    /// nothing on it changed here.
    /// </summary>
    /// <param name="order">The order.</param>
    void MarkChanged(Order order);

    /// <summary>Loads an order with its lines, for modification.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked order, or null when it does not exist in this organization.</returns>
    Task<Order?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Loads the order a cart became, if any.</summary>
    /// <param name="cartId">The cart.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The order, or null.</returns>
    /// <remarks>
    /// Used by checkout to answer a retry that arrived with a different idempotency key: the cart
    /// already became an order, and the honest response is that order rather than a second one.
    /// </remarks>
    Task<Order?> GetByCartAsync(Guid cartId, CancellationToken cancellationToken);

    /// <summary>Reads a page of the organization's orders, newest first.</summary>
    /// <param name="status">Filter by status, or null for all.</param>
    /// <param name="from">Earliest creation time to include, or null.</param>
    /// <param name="after">Cursor position from a previous page, or null to start.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// Up to <paramref name="limit"/> orders, each with the payment it was bought with, if any.
    /// </returns>
    /// <remarks>From the reporting database, so a few seconds behind when there is one (ADR 0021).</remarks>
    Task<IReadOnlyList<(Order Order, Payment? Payment)>> ListAsync(
        OrderStatus? status,
        DateTimeOffset? from,
        (DateTimeOffset CreatedAt, Guid Id)? after,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Loads an order regardless of tenant, for the webhook path.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked order, or null.</returns>
    /// <remarks>
    /// <strong>The second deliberate cross-tenant read in this module</strong>, and it exists for
    /// the same reason as <see cref="IPaymentRepository.GetByProviderRefAsync"/>: a provider
    /// webhook authenticates with a signature, so the organization is not known until the payment
    /// it names has been resolved. The caller must already hold that payment, so the order id is
    /// not something a client can supply.
    /// </remarks>
    Task<Order?> GetCrossTenantAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Finds orders left pending payment too long, across all tenants.</summary>
    /// <param name="pendingSince">Orders created before this are candidates.</param>
    /// <param name="createdAfter">
    /// Where the previous batch ended, or null for the first. An order that has to stay pending
    /// would otherwise come back in every batch and hide the ones behind it.
    /// </param>
    /// <param name="batchSize">Most orders to return, oldest first.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Orders the reconciler should ask the provider about.</returns>
    /// <remarks>
    /// Cross-tenant, because the reconciler runs in the worker and has no tenant. Spec section 9:
    /// the reconciler polls "for orders PendingPayment longer than 10 minutes and applies the real
    /// status", which is the answer to a webhook that never arrived.
    /// </remarks>
    Task<IReadOnlyList<Order>> ListStalePendingAsync(
        DateTimeOffset pendingSince,
        DateTimeOffset? createdAfter,
        int batchSize,
        CancellationToken cancellationToken);
}

/// <summary>Payment persistence.</summary>
public interface IPaymentRepository
{
    /// <summary>Stages a new payment for insert.</summary>
    /// <param name="payment">The payment to add.</param>
    void Add(Payment payment);

    /// <summary>Loads the payment an order was bought with, not an exchange top-up, for modification.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked payment, or null.</returns>
    Task<Payment?> GetByOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Loads the top-up for an exchange, ignoring tenant scoping, for modification.</summary>
    /// <param name="exchangeId">The exchange.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The payment, or null when the provider was never asked for one.</returns>
    Task<Payment?> GetTopUpAsync(Guid exchangeId, CancellationToken cancellationToken);

    /// <summary>Loads every payment taken for an order, the original sale first, for modification.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Payments the provider confirmed, including any since refunded.</returns>
    /// <remarks>Ignores tenant scoping, because the worker settles refunds too.</remarks>
    Task<IReadOnlyList<Payment>> ListTakenAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Loads a payment by the provider's reference, ignoring tenant scoping.</summary>
    /// <param name="provider">The provider's name.</param>
    /// <param name="providerRef">The provider's identifier for the payment.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked payment, or null.</returns>
    /// <remarks>
    /// <strong>Deliberately cross-tenant.</strong> A webhook authenticates with a signature, not a
    /// tenant token, so the organization is unknown until this lookup resolves it. The provider
    /// reference is unique per provider and is not guessable, and the caller is a signature-verified
    /// webhook rather than a client, so this is not a tenant-scoping hole — but it is the one read
    /// in the order module that crosses tenants, which is why it says so here.
    /// </remarks>
    Task<Payment?> GetByProviderRefAsync(
        string provider,
        string providerRef,
        CancellationToken cancellationToken);
}

/// <summary>Received provider events, for deduplication.</summary>
public interface IInboxRepository
{
    /// <summary>Records a received event, or reports that it was already seen.</summary>
    /// <param name="message">The event to record.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The stored message and whether this call was the one that recorded it. False means the
    /// provider has delivered this event before.
    /// </returns>
    /// <remarks>
    /// The duplicate check is the unique index on <c>(Provider, EventId)</c>, not a read followed
    /// by an insert: a provider retrying a webhook may deliver both copies at once, and two readers
    /// both finding "not seen" would convert the holds twice.
    /// </remarks>
    Task<(InboxMessage Message, bool IsNew)> ReceiveAsync(
        InboxMessage message,
        CancellationToken cancellationToken);
}
