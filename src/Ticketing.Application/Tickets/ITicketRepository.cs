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

    /// <summary>Moves the entry window of a slot's unused tickets to match the slot.</summary>
    /// <param name="slotId">The slot that moved.</param>
    /// <param name="validFrom">New start of the entry window.</param>
    /// <param name="validTo">New end of the entry window.</param>
    /// <param name="at">When, so the change reaches scanners in their next manifest delta.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many tickets moved.</returns>
    /// <remarks>
    /// Runs immediately as one statement, so call it inside the transaction that moves the slot.
    /// </remarks>
    Task<int> MoveEntryWindowAsync(
        Guid slotId,
        DateTimeOffset validFrom,
        DateTimeOffset validTo,
        DateTimeOffset at,
        CancellationToken cancellationToken);

    /// <summary>Counts a slot's still-live admissions, for a cancellation's total.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many tickets are still issued and unredeemed.</returns>
    Task<int> CountLiveForSlotAsync(Guid slotId, CancellationToken cancellationToken);

    /// <summary>Takes one batch of a slot's still-live admissions, for cancellation clean-up.</summary>
    /// <param name="slotId">The slot being cancelled.</param>
    /// <param name="limit">Most tickets to return. Spec section 11 uses 100.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Up to <paramref name="limit"/> tracked, unredeemed tickets awaiting the void.</returns>
    /// <remarks>
    /// Cross-tenant, because the worker has no tenant and the buyers of a cancelled slot are owed
    /// their admissions back whichever organization sold them (ADR 0007). The slot id comes from a
    /// cancellation row this host wrote, never from a client.
    ///
    /// Each pass asks for the live ones rather than paging by cursor, so a batch that fails part
    /// way is simply picked up again on the next tick: progress is the ticket's own status, which
    /// is the only thing a retry can trust.
    /// </remarks>
    Task<IReadOnlyList<Ticket>> ListLiveForSlotCrossTenantAsync(
        Guid slotId,
        int limit,
        CancellationToken cancellationToken);
}
