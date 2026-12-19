using Ticketing.Domain.Inventory;

namespace Ticketing.Application.Inventory;

/// <summary>
/// Creating and reading inventory pools, as opposed to changing their counters.
/// </summary>
/// <remarks>
/// Separate from <see cref="IInventoryRepository"/> on purpose. Opening a pool is ordinary
/// administrative work that belongs in the same unit of work as the slot it serves, so it goes
/// through EF Core. Changing a counter is the hot path, is never part of anyone else's
/// transaction, and goes through hand-written SQL. Keeping the two behind one interface would
/// make it easy to reach for the wrong one.
/// </remarks>
public interface IInventoryPoolRepository
{
    /// <summary>Stages a pool for insert.</summary>
    /// <param name="pool">The pool to add.</param>
    void Add(InventoryPool pool);

    /// <summary>Stages several pools for insert.</summary>
    /// <param name="pools">The pools to add.</param>
    void AddRange(IEnumerable<InventoryPool> pools);
}
