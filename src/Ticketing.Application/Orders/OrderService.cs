using Ticketing.Application.Common;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>Reading orders (spec section 4).</summary>
/// <param name="orders">Order persistence.</param>
/// <param name="payments">Payment persistence, so an order can report its payment's state.</param>
public sealed class OrderService(IOrderRepository orders, IPaymentRepository payments)
{
    /// <summary>Reads one order.</summary>
    /// <param name="id">The order id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The order, or <see cref="OrderErrors.NotFound"/>.</returns>
    /// <remarks>
    /// Spec section 9 step 7: this is how a client learns the result of a purchase when it is not
    /// listening for the webhook.
    /// </remarks>
    public async Task<Result<OrderResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var order = await orders.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (order is null)
        {
            return Result<OrderResponse>.Failure(OrderErrors.NotFound);
        }

        var payment = await payments.GetByOrderAsync(id, cancellationToken).ConfigureAwait(false);

        return Result<OrderResponse>.Success(OrderMapping.ToResponse(order, payment));
    }

    /// <summary>Reads a page of orders, newest first.</summary>
    /// <param name="status">Filter by status, or null for all.</param>
    /// <param name="from">Earliest creation time to include, or null.</param>
    /// <param name="cursor">Opaque cursor from a previous page, or null to start.</param>
    /// <param name="limit">Requested page size; clamped to the allowed range.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of orders.</returns>
    public async Task<Result<Page<OrderResponse>>> ListAsync(
        OrderStatus? status,
        DateTimeOffset? from,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var after = Cursor.DecodeTimestamped(cursor);
        if (after.IsFailure)
        {
            return Result<Page<OrderResponse>>.Failure(after.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        var rows = await orders
            .ListAsync(status, from, after.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var page = (hasMore ? rows.Take(pageSize) : rows).ToList();

        // Payments are read per order rather than joined. The page is at most 200 rows and this
        // endpoint is an admin read, not a hot path; a join would complicate the mapping for a
        // saving nobody is waiting on.
        var items = new List<OrderResponse>(page.Count);
        foreach (var order in page)
        {
            var payment = await payments
                .GetByOrderAsync(order.Id, cancellationToken)
                .ConfigureAwait(false);

            items.Add(OrderMapping.ToResponse(order, payment));
        }

        var nextCursor = hasMore && page.Count > 0
            ? Cursor.Encode(page[^1].CreatedAt, page[^1].Id)
            : null;

        return Result<Page<OrderResponse>>.Success(new Page<OrderResponse>(items, nextCursor));
    }
}
