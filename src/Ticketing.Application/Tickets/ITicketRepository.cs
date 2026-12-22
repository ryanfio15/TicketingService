using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>Persistence for issued admissions (docs/design/phase1.md section 10).</summary>
/// <remarks>
/// The redemption statement will live here too, for the reason given on <see cref="Ticket"/>:
/// invariant 2 makes "two concurrent scans admit exactly once" a property of one guarded UPDATE
/// rather than of anything the aggregate can enforce in memory.
/// </remarks>
public interface ITicketRepository
{
    /// <summary>Stages a ticket for the current transaction.</summary>
    /// <param name="ticket">The ticket to add.</param>
    void Add(Ticket ticket);

    /// <summary>Loads one ticket for the caller's organization.</summary>
    /// <param name="id">The ticket id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked ticket, or null when it is not this organization's.</returns>
    Task<Ticket?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads an order's tickets, for delivery.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its tickets, oldest first, or empty when it has none.</returns>
    Task<IReadOnlyList<Ticket>> ListByOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Lists a slot's tickets for an offline manifest (spec section 10).</summary>
    /// <param name="slotId">The slot being worked.</param>
    /// <param name="since">
    /// Only tickets changed at or after this instant, or null for the whole slot.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tickets, oldest change first.</returns>
    Task<IReadOnlyList<Ticket>> ListForManifestAsync(
        Guid slotId,
        DateTimeOffset? since,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads an order's tickets without the tenant filter, for the confirmation paths that have
    /// no tenant.
    /// </summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its tickets, oldest first, or empty when it has none.</returns>
    /// <remarks>
    /// Separate from <see cref="ListByOrderAsync"/> rather than a flag, so that every caller of
    /// the filtered read stays filtered and the cross-tenant one is visible at the call site.
    /// The provider webhook and the reconciler both need this: they confirm an order whose
    /// tenant they only learn from the payment, and issuance has to be idempotent against a
    /// redelivered event, which means first asking whether tickets already exist (ADR 0007).
    /// </remarks>
    Task<IReadOnlyList<Ticket>> ListByOrderCrossTenantAsync(
        Guid orderId,
        CancellationToken cancellationToken);
}
