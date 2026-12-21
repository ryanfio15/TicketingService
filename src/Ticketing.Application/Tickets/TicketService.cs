using Ticketing.Application.Orders;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Tickets;

/// <summary>Reading issued admissions (docs/design/phase1.md section 10).</summary>
/// <param name="tickets">Ticket persistence.</param>
/// <param name="orders">Order lookup, to tell "no such order" from "no tickets yet".</param>
public sealed class TicketService(ITicketRepository tickets, IOrderRepository orders)
{
    /// <summary>Lists an order's tickets.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its tickets, or <see cref="OrderErrors.NotFound"/>.</returns>
    /// <remarks>
    /// An order that exists but is still <c>PendingPayment</c> answers with an empty list rather
    /// than a 404: nothing is wrong, the buyer simply has not paid yet, and a client polling for
    /// its tickets should see "not yet" rather than "no such order".
    /// </remarks>
    public async Task<Result<IReadOnlyList<TicketResponse>>> ListForOrderAsync(
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var order = await orders.GetAsync(orderId, cancellationToken).ConfigureAwait(false);
        if (order is null)
        {
            return Result<IReadOnlyList<TicketResponse>>.Failure(OrderErrors.NotFound);
        }

        var issued = await tickets.ListByOrderAsync(orderId, cancellationToken).ConfigureAwait(false);

        return Result<IReadOnlyList<TicketResponse>>.Success(
            [.. issued.Select(TicketMapping.ToResponse)]);
    }
}
