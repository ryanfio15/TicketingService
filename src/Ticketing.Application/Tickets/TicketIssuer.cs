using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>
/// Issues admissions for an order that has just been confirmed
/// (docs/design/phase1.md sections 9 and 10).
/// </summary>
/// <remarks>
/// <para>
/// Called inside the confirmation transaction, not from a consumer of the
/// <c>order.confirmed</c> event. Spec section 9 step 6 lists "tickets issued" among the things
/// that happen in that one transaction, and it is the safer arrangement: there is no window in
/// which a buyer holds a confirmed order with nothing to scan, and nothing to reconcile if a
/// consumer never runs.
/// </para>
/// <para>
/// Issuance is idempotent by asking whether the order already has tickets. The confirmation path
/// can run twice — a redelivered webhook that the inbox has not yet recorded, or the reconciler
/// finishing what a lost callback started — and the second run must not double every admission.
/// </para>
/// </remarks>
/// <param name="tickets">Ticket persistence.</param>
/// <param name="slots">Slot lookup, for the entry window.</param>
/// <param name="cancellations">Clean-ups of cancelled slots, which take back what is issued too late.</param>
public sealed class TicketIssuer(
    ITicketRepository tickets,
    ISlotRepository slots,
    ISlotCancellationRepository cancellations)
{
    /// <summary>
    /// How long before a slot starts its tickets become valid.
    /// </summary>
    /// <remarks>
    /// Spec section 10 wants this configurable per product ("for example 30 minutes before start
    /// until end"). Products carry no such field yet, so every ticket gets this, the same way
    /// holds took <c>Hold.DefaultHoldMinutes</c> before products could override it. Recorded as
    /// carried work in docs/progress.md.
    /// </remarks>
    public const int DefaultEntryWindowMinutes = 30;

    /// <summary>When a slot's tickets start admitting.</summary>
    /// <param name="startsAt">The slot's start.</param>
    /// <returns>The start of the entry window.</returns>
    public static DateTimeOffset EntryOpensAt(DateTimeOffset startsAt) =>
        startsAt.AddMinutes(-DefaultEntryWindowMinutes);

    /// <summary>Issues one ticket per unit on every line of a confirmed order.</summary>
    /// <param name="order">The order being confirmed. Its lines carry slot and quantity.</param>
    /// <param name="issuedAt">The confirmation instant.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tickets issued, or the ones already present when this ran before.</returns>
    public async Task<IReadOnlyList<Ticket>> IssueForAsync(
        Order order,
        DateTimeOffset issuedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        var existing = await tickets
            .ListByOrderCrossTenantAsync(order.Id, cancellationToken)
            .ConfigureAwait(false);

        if (existing.Count > 0)
        {
            return existing;
        }

        return await IssueLinesAsync(
            order.OrganizationId,
            order.Id,
            [.. order.Lines.Select(l => new SoldLine(l.Id, l.SlotId, l.TicketTypeId, l.HoldId, l.Quantity))],
            issuedAt,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Issues one ticket per unit on the given lines, without asking whether it already did.</summary>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="orderId">The order, which may be in another database.</param>
    /// <param name="lines">Lines whose slots are in this one.</param>
    /// <param name="issuedAt">The confirmation instant.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <param name="replacing">For an exchange, the tickets these replace, one per unit.</param>
    /// <returns>The tickets, staged and not yet saved.</returns>
    public async Task<IReadOnlyList<Ticket>> IssueLinesAsync(
        Guid organizationId,
        Guid orderId,
        IReadOnlyList<SoldLine> lines,
        DateTimeOffset issuedAt,
        CancellationToken cancellationToken,
        IReadOnlyList<ReplacedTicket>? replacing = null)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var issued = new List<Ticket>();

        foreach (var line in lines)
        {
            var slot = await slots
                .GetCrossTenantAsync(line.SlotId, cancellationToken)
                .ConfigureAwait(false);

            if (slot is null)
            {
                // The order references a slot that no longer exists. Confirmation has already
                // happened and the money is taken, so refusing here would strand the order; the
                // honest outcome is to issue nothing for the line and let the after-sale path
                // deal with it, which is what slot cancellation does anyway.
                continue;
            }

            var validFrom = EntryOpensAt(slot.StartsAt);

            for (var unit = 0; unit < line.Quantity; unit++)
            {
                var ticket = Ticket.Issue(
                    organizationId,
                    orderId,
                    line.Id,
                    line.SlotId,
                    line.TicketTypeId,
                    validFrom,
                    slot.EndsAt,
                    issuedAt,
                    exchangedFromTicketId: replacing?[unit].Id,
                    id: replacing?[unit].ReplacementId);

                if (ticket.IsFailure)
                {
                    // Issue() only fails on inputs this method controls, so a failure here is a
                    // bug in the caller rather than a business outcome worth reporting.
                    throw new InvalidOperationException(
                        $"Could not issue a ticket for order {orderId}: {ticket.Error.Code}.");
                }

                tickets.Add(ticket.Value);
                issued.Add(ticket.Value);
            }

            if (slot.Status == SlotStatus.Cancelled)
            {
                // Paid while the slot was being cancelled. The clean-up's own row changes with this, so
                // it cannot finish at the same moment without seeing these tickets.
                var cancellation = await cancellations
                    .FindBySlotCrossTenantAsync(line.SlotId, cancellationToken)
                    .ConfigureAwait(false);

                cancellation?.AddLateTickets(line.Quantity);
            }
        }

        return issued;
    }
}
