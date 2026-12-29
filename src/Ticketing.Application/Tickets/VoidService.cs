using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Orders;
using Ticketing.Application.Pricing;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>Invalidating a ticket with no money movement (docs/design/phase1.md section 11).</summary>
/// <param name="tickets">Ticket persistence.</param>
/// <param name="orders">Order lookup, for the channel that made the sale.</param>
/// <param name="slots">Slot lookup, for whether units come back.</param>
/// <param name="inventory">Returns units to the pool.</param>
/// <param name="promoCodes">Promo-code use accounting.</param>
/// <param name="outbox">Events, in the same transaction (invariant 5).</param>
/// <param name="auditLog">Sensitive actions are audited (invariant 9).</param>
/// <param name="router">Says whether the order is on the ticket's shard.</param>
/// <param name="shards">Reaches it when it is not.</param>
/// <param name="unitOfWork">Commits the change.</param>
/// <param name="timeProvider">Clock.</param>
public sealed class VoidService(
    ITicketRepository tickets,
    IOrderRepository orders,
    ISlotRepository slots,
    IInventoryRepository inventory,
    IPromoCodeStore promoCodes,
    IOutbox outbox,
    IAuditLog auditLog,
    IShardRouter router,
    IShardRunner shards,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Voids one ticket.</summary>
    /// <param name="ticketId">The admission to withdraw.</param>
    /// <param name="request">Why, and any notes.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The voided ticket, or why it was refused.</returns>
    /// <remarks>
    /// No money moves. Spec section 11 is explicit that a void is paired with a refund when money
    /// has to go back, which keeps the two decisions separate: withdrawing an admission and
    /// returning its price are different authorisations, and conflating them would let one role
    /// perform both by accident.
    /// </remarks>
    public async Task<Result<TicketResponse>> VoidAsync(
        Guid ticketId,
        VoidTicketRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ReasonCode is not { } reasonCode)
        {
            return Result<TicketResponse>.Failure(TicketErrors.VoidReasonRequired);
        }

        var ticket = await tickets.GetAsync(ticketId, cancellationToken).ConfigureAwait(false);
        if (ticket is null)
        {
            return Result<TicketResponse>.Failure(TicketErrors.NotFound);
        }

        if (ticket.Status == TicketStatus.Voided)
        {
            // Done before. Going on would give its unit back a second time.
            return Result<TicketResponse>.Success(TicketMapping.ToResponse(ticket));
        }

        var reason = string.IsNullOrWhiteSpace(request.Notes)
            ? reasonCode.ToString()
            : $"{reasonCode}: {request.Notes.Trim()}";

        var voidedAt = timeProvider.GetUtcNow();

        var voided = ticket.Void(reason, voidedAt);
        if (voided.IsFailure)
        {
            return Result<TicketResponse>.Failure(voided.Error);
        }

        // Spec section 11: a void returns inventory "only if configured". Returning it while the
        // slot is still ahead is the useful default -- a withdrawn admission that leaves its seat
        // unsellable costs the venue the seat twice.
        var order = await FindOrderAsync(ticket.OrderId, cancellationToken).ConfigureAwait(false);

        if (order is not null && order.Lines.All(line => line.Id != ticket.OrderLineId))
        {
            // Issued by an exchange that has not reached the order yet. Its pool is not known until then.
            return Result<TicketResponse>.Failure(ExchangeErrors.InProgress);
        }

        // The maintainer's M4 decision, finally wired up: a void returns the promo-code use, a
        // refund does not. A void means the sale never really happened, so the campaign should
        // not be charged for it. ReturnForOrderAsync is guarded by ReturnedAt IS NULL, so a
        // ticket voided twice returns the use once.
        await promoCodes
            .ReturnForOrderAsync(
                ticket.OrderId,
                ticket.OrganizationId,
                timeProvider.GetUtcNow(),
                cancellationToken)
            .ConfigureAwait(false);

        outbox.Queue(
            ticket.OrganizationId,
            "ticket.voided",
            TicketEvent(ticket, reasonCode, voidedAt),
            EventAudience.Sale(order?.ChannelId));

        auditLog.Record(
            nameof(Ticket),
            ticket.Id.ToString(),
            "Voided",
            after: TicketEvent(ticket, reasonCode, voidedAt));

        await unitOfWork
            .SaveChangesAsync(
                token => ReturnUnitAsync(ticket, order, token),
                cancellationToken)
            .ConfigureAwait(false);

        return Result<TicketResponse>.Success(TicketMapping.ToResponse(ticket));
    }

    /// <summary>The order names the pool and the channel. It may be on another shard.</summary>
    private async Task<Order?> FindOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        await router.IsHereAsync(orderId, cancellationToken).ConfigureAwait(false)
            ? await orders.GetAsync(orderId, cancellationToken).ConfigureAwait(false)
            : await shards
                .RunNearAsync<IOrderRepository, Order?>(
                    orderId,
                    (there, token) => there.GetAsync(orderId, token),
                    cancellationToken)
                .ConfigureAwait(false);

    private async Task ReturnUnitAsync(
        Ticket ticket,
        Order? order,
        CancellationToken cancellationToken)
    {
        var slot = await slots.GetAsync(ticket.SlotId, cancellationToken).ConfigureAwait(false);
        var line = order?.Lines.FirstOrDefault(l => l.Id == ticket.OrderLineId);

        if (line is null || slot is null || slot.StartsAt <= timeProvider.GetUtcNow())
        {
            return;
        }

        await inventory
            .ReturnSoldUnitsInTransactionAsync(line.HoldId, ticket.OrganizationId, 1, cancellationToken)
            .ConfigureAwait(false);
    }

    private static string TicketEvent(
        Ticket ticket,
        VoidReasonCode reasonCode,
        DateTimeOffset voidedAt) =>
        $$"""
        {"ticketId":"{{ticket.Id}}","orderId":"{{ticket.OrderId}}","organizationId":"{{ticket.OrganizationId}}","slotId":"{{ticket.SlotId}}","reasonCode":"{{reasonCode}}","status":"{{ticket.Status}}","voidedAt":"{{voidedAt.ToString("O", CultureInfo.InvariantCulture)}}"}
        """;
}
