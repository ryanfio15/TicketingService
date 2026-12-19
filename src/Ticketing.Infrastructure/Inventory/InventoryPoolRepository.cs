using Ticketing.Application.Inventory;
using Ticketing.Domain.Inventory;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Inventory;

/// <summary>EF Core implementation of <see cref="IInventoryPoolRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class InventoryPoolRepository(TicketingDbContext context) : IInventoryPoolRepository
{
    /// <inheritdoc />
    public void Add(InventoryPool pool) => context.InventoryPools.Add(pool);

    /// <inheritdoc />
    public void AddRange(IEnumerable<InventoryPool> pools) => context.InventoryPools.AddRange(pools);
}
