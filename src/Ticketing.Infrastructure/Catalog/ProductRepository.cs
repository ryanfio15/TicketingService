using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Catalog.Products;
using Ticketing.Domain.Catalog;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Catalog;

/// <summary>EF Core implementation of <see cref="IProductRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
/// <param name="shards">Asks every shard, for lists that span events.</param>
internal sealed class ProductRepository(
    TicketingDbContext context,
    ShardFanOut shards) : IProductRepository
{
    /// <inheritdoc />
    public void Add(Product product) => context.Products.Add(product);

    /// <inheritdoc />
    public Task<Product?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Products.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Product>> ListAsync(
        Guid? venueId,
        ProductStatus? status,
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        var pages = await shards
            .QueryAsync(
                async (shard, token) =>
                {
                    var query = shard.Products.AsNoTracking();

                    if (venueId is not null)
                    {
                        query = query.Where(p => p.VenueId == venueId.Value);
                    }

                    if (status is not null)
                    {
                        query = query.Where(p => p.Status == status.Value);
                    }

                    if (afterId is not null)
                    {
                        query = query.Where(p => p.Id > afterId.Value);
                    }

                    return await query
                        .OrderBy(p => p.Id)
                        .Take(limit)
                        .ToListAsync(token)
                        .ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);

        // Each shard's page is already in this order, so one page of the merged list is certain to be
        // among them.
        return [.. pages
            .SelectMany(page => page)
            .OrderBy(product => product.Id, ShardFanOut.IdOrder)
            .Take(limit)];
    }

    /// <inheritdoc />
    public Task<bool> VenueExistsAsync(Guid venueId, CancellationToken cancellationToken) =>
        context.Venues.AsNoTracking().AnyAsync(v => v.Id == venueId, cancellationToken);
}

/// <summary>
/// Reads publish readiness from the catalog.
/// </summary>
/// <remarks>
/// The context is already scoped to the caller's organization by the global query filter, so
/// these counts cannot read another tenant's configuration.
/// </remarks>
/// <param name="context">The write-side context.</param>
internal sealed class ProductReadinessReader(TicketingDbContext context) : IProductReadinessReader
{
    /// <inheritdoc />
    public async Task<ProductReadiness> GetAsync(
        Guid productId,
        DateTimeOffset asOf,
        CancellationToken cancellationToken)
    {
        // Only active ticket types count. A product whose every category has been withdrawn
        // from sale has nothing a buyer could choose, so it is not sellable.
        var active = context.TicketTypes
            .AsNoTracking()
            .Where(t => t.ProductId == productId && t.IsActive);

        var ticketTypeCount = await active.CountAsync(cancellationToken).ConfigureAwait(false);

        // Counted rather than fetched: "every one has a price" is the absence of any unpriced
        // one, and an empty set must not read as satisfied when there are no ticket types.
        var unpricedCount = await active
            .CountAsync(t => t.BasePriceAmount == null, cancellationToken)
            .ConfigureAwait(false);

        // Only scheduled slots that have not already happened count. A product whose every
        // occurrence is in the past, or cancelled, has nothing left to sell however complete
        // the rest of its configuration looks.
        var futureSlotCount = await context.Slots
            .AsNoTracking()
            .CountAsync(
                s => s.ProductId == productId
                    && s.Status == SlotStatus.Scheduled
                    && s.StartsAt > asOf,
                cancellationToken)
            .ConfigureAwait(false);

        return new ProductReadiness(
            TicketTypeCount: ticketTypeCount,
            EveryTicketTypeHasAPrice: ticketTypeCount > 0 && unpricedCount == 0,
            FutureSlotCount: futureSlotCount);
    }
}
