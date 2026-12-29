using Ticketing.Application.Orders;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>Reading issued admissions (docs/design/phase1.md section 10).</summary>
/// <param name="tickets">Ticket persistence.</param>
/// <param name="orders">Order lookup, to tell "no such order" from "no tickets yet".</param>
/// <param name="signer">Barcode signing (ADR 0008).</param>
/// <param name="orderTickets">Finds an order's tickets, wherever their events are.</param>
public sealed class TicketService(
    ITicketRepository tickets,
    IOrderRepository orders,
    ITicketSigner signer,
    OrderTickets orderTickets)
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

        var issued = await orderTickets.ListAsync(order, cancellationToken).ConfigureAwait(false);

        return Result<IReadOnlyList<TicketResponse>>.Success(
            [.. issued.Select(TicketMapping.ToResponse)]);
    }

    /// <summary>Builds the signed token a QR carries for one ticket.</summary>
    /// <param name="ticketId">The ticket.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The token, or <see cref="TicketErrors.NotFound"/>.</returns>
    /// <remarks>
    /// Signed on demand rather than stored. The payload is derived entirely from the ticket, so
    /// keeping a copy would only create a second thing to invalidate on reissue — and a stored
    /// token signed by a key since retired would be indistinguishable from a forgery.
    /// </remarks>
    public async Task<Result<string>> GetBarcodeTokenAsync(
        Guid ticketId,
        CancellationToken cancellationToken)
    {
        var ticket = await tickets.GetAsync(ticketId, cancellationToken).ConfigureAwait(false);
        if (ticket is null)
        {
            return Result<string>.Failure(TicketErrors.NotFound);
        }

        var token = await signer
            .SignAsync(ticket.OrganizationId, BarcodePayload.For(ticket), cancellationToken)
            .ConfigureAwait(false);

        return Result<string>.Success(token);
    }
}
