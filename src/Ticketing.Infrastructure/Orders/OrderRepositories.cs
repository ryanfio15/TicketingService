using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Orders;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Reporting;

namespace Ticketing.Infrastructure.Orders;

/// <summary>EF Core implementation of <see cref="ICartRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class CartRepository(TicketingDbContext context) : ICartRepository
{
    /// <inheritdoc />
    public void Add(Cart cart) => context.Carts.Add(cart);

    /// <inheritdoc />
    public Task<Cart?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Carts.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Cart>> ListStaleOpenAsync(
        DateTimeOffset createdBefore,
        int batchSize,
        CancellationToken cancellationToken) =>
        await context.Carts
            .IgnoreQueryFilters()
            .Where(c => c.Status == CartStatus.Open && c.CreatedAt < createdBefore)
            .OrderBy(c => c.CreatedAt)
            .Take(batchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

/// <summary>EF Core implementation of <see cref="IOrderRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
/// <param name="reporting">Where lists are read.</param>
internal sealed class OrderRepository(
    TicketingDbContext context,
    ReportingDatabase reporting) : IOrderRepository
{
    /// <inheritdoc />
    public void Add(Order order) => context.Orders.Add(order);

    /// <inheritdoc />
    public void MarkChanged(Order order)
    {
        var entry = context.Entry(order);

        if (entry.State == EntityState.Unchanged)
        {
            entry.Property(o => o.Status).IsModified = true;
        }
    }

    /// <inheritdoc />
    public Task<Order?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Orders.FirstOrDefaultAsync(o => o.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<Order?> GetByCartAsync(Guid cartId, CancellationToken cancellationToken) =>
        context.Orders.FirstOrDefaultAsync(o => o.CartId == cartId, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<(Order Order, Payment? Payment)>> ListAsync(
        OrderStatus? status,
        DateTimeOffset? from,
        (DateTimeOffset CreatedAt, Guid Id)? after,
        int limit,
        CancellationToken cancellationToken)
    {
        return await reporting
            .QueryAsync(
                async (database, token) =>
                {
                    var query = database.Orders.AsNoTracking();

                    if (status is { } wanted)
                    {
                        query = query.Where(o => o.Status == wanted);
                    }

                    if (from is { } earliest)
                    {
                        query = query.Where(o => o.CreatedAt >= earliest);
                    }

                    if (after is { } cursor)
                    {
                        // Newest first, so the page continues at rows strictly older than the cursor. The id
                        // breaks ties, because two orders can share a creation instant.
                        query = query.Where(o => o.CreatedAt < cursor.CreatedAt
                            || (o.CreatedAt == cursor.CreatedAt && o.Id < cursor.Id));
                    }

                    var orders = await query
                        .OrderByDescending(o => o.CreatedAt)
                        .ThenByDescending(o => o.Id)
                        .Take(limit)
                        .ToListAsync(token)
                        .ConfigureAwait(false);

                    var ids = orders.Select(order => order.Id).ToList();

                    var payments = await database.Payments
                        .AsNoTracking()
                        .Where(p => ids.Contains(p.OrderId) && p.Purpose == PaymentPurpose.OrderCheckout)
                        .ToListAsync(token)
                        .ConfigureAwait(false);
                    var byOrder = payments.ToLookup(payment => payment.OrderId);

                    return (IReadOnlyList<(Order, Payment?)>)
                        [.. orders.Select(order => (order, byOrder[order.Id].FirstOrDefault()))];
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Order?> GetCrossTenantAsync(Guid id, CancellationToken cancellationToken) =>
        context.Orders.IgnoreQueryFilters().FirstOrDefaultAsync(o => o.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Order>> ListStalePendingAsync(
        DateTimeOffset pendingSince,
        DateTimeOffset? createdAfter,
        int batchSize,
        CancellationToken cancellationToken) =>
        await context.Orders
            .IgnoreQueryFilters()
            .Where(o => o.Status == OrderStatus.PendingPayment
                && o.CreatedAt < pendingSince
                && (createdAfter == null || o.CreatedAt > createdAfter))
            .OrderBy(o => o.CreatedAt)
            .Take(batchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

/// <summary>EF Core implementation of <see cref="IPaymentRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class PaymentRepository(TicketingDbContext context) : IPaymentRepository
{
    /// <inheritdoc />
    public void Add(Payment payment) => context.Payments.Add(payment);

    /// <inheritdoc />
    /// <remarks>
    /// <c>FORCESEEK</c> because a new shard starts empty. The first checkout there got a plan that
    /// reads the whole table, and SQL Server kept it for 56,000 checkouts in a load test.
    /// </remarks>
    public Task<Payment?> GetByOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        context.Payments
            .FromSql($"SELECT * FROM Payments WITH (FORCESEEK) WHERE OrderId = {orderId}")
            // Cross-tenant deliberately, like GetByProviderRefAsync. The reconciler runs in the
            // worker, which has no request and therefore no tenant, so the filter resolves to
            // Guid.Empty and matches nothing. Without this a payment that plainly exists read as
            // null, the reconciler took that as "checkout never got an intent", and expired a
            // paid order: money kept, seats released, no refund. The order id comes from the
            // worker's own stale-order scan, never from a client.
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                p => p.Purpose == PaymentPurpose.OrderCheckout,
                cancellationToken);

    /// <inheritdoc />
    public Task<Payment?> GetTopUpAsync(Guid exchangeId, CancellationToken cancellationToken) =>
        context.Payments
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.ExchangeId == exchangeId, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Payment>> ListTakenAsync(
        Guid orderId,
        CancellationToken cancellationToken) =>
        await context.Payments
            .IgnoreQueryFilters()
            .Where(p => p.OrderId == orderId
                && (p.Status == PaymentStatus.Succeeded
                    || p.Status == PaymentStatus.PartiallyRefunded
                    || p.Status == PaymentStatus.Refunded))
            .OrderBy(p => p.Purpose)
            .ThenBy(p => p.CreatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<Payment?> GetByProviderRefAsync(
        string provider,
        string providerRef,
        CancellationToken cancellationToken) =>
        context.Payments
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                p => p.Provider == provider && p.ProviderRef == providerRef,
                cancellationToken);
}

/// <summary>EF Core implementation of <see cref="IInboxRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class InboxRepository(TicketingDbContext context) : IInboxRepository
{
    private const int UniqueViolation = 2601;
    private const int DuplicateKey = 2627;

    /// <inheritdoc />
    public async Task<(InboxMessage Message, bool IsNew)> ReceiveAsync(
        InboxMessage message,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        context.InboxMessages.Add(message);

        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return (message, true);
        }
        catch (DbUpdateException ex) when (IsDuplicate(ex))
        {
            // Already delivered. Losing this race is the normal path for a provider retry, so the
            // insert is the check rather than a preceding read.
            context.Entry(message).State = EntityState.Detached;

            var existing = await context.InboxMessages
                .IgnoreQueryFilters()
                .FirstAsync(
                    m => m.Provider == message.Provider && m.EventId == message.EventId,
                    cancellationToken)
                .ConfigureAwait(false);

            return (existing, false);
        }
    }

    private static bool IsDuplicate(DbUpdateException exception) =>
        exception.InnerException is SqlException sql
        && sql.Number is UniqueViolation or DuplicateKey;
}
