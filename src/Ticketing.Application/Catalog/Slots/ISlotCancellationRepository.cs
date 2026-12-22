using Ticketing.Domain.Catalog;

namespace Ticketing.Application.Catalog.Slots;

/// <summary>Persistence for slot cancellations (docs/design/phase1.md section 11).</summary>
public interface ISlotCancellationRepository
{
    /// <summary>Stages a cancellation for the current transaction.</summary>
    /// <param name="cancellation">The cancellation to add.</param>
    void Add(SlotCancellation cancellation);

    /// <summary>Reads a slot's cancellation, for the admin progress view.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The cancellation, or null when the slot has not been cancelled.</returns>
    Task<SlotCancellation?> FindBySlotAsync(Guid slotId, CancellationToken cancellationToken);

    /// <summary>Reads one slot's cancellation without the tenant filter.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked cancellation, or null when there is none in any organization.</returns>
    /// <remarks>
    /// For the worker, which has no tenant. The slot id always comes from a cancellation row the
    /// admin API wrote, never from a client (ADR 0007).
    /// </remarks>
    Task<SlotCancellation?> FindBySlotCrossTenantAsync(
        Guid slotId,
        CancellationToken cancellationToken);

    /// <summary>Lists cancellations the worker still has work to do on.</summary>
    /// <param name="limit">Most rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Unfinished cancellations, oldest first.</returns>
    /// <remarks>
    /// Cross-tenant, like every worker scan: a cancelled slot's buyers are owed their money
    /// whichever organization sold to them (ADR 0007).
    /// </remarks>
    Task<IReadOnlyList<SlotCancellation>> ListUnfinishedAsync(
        int limit,
        CancellationToken cancellationToken);
}
