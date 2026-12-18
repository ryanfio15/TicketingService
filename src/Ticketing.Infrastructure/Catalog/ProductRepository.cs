using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Catalog.Products;
using Ticketing.Domain.Catalog;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Catalog;

/// <summary>EF Core implementation of <see cref="IProductRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class ProductRepository(TicketingDbContext context) : IProductRepository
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
        var query = context.Products.AsNoTracking();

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
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> VenueExistsAsync(Guid venueId, CancellationToken cancellationToken) =>
        context.Venues.AsNoTracking().AnyAsync(v => v.Id == venueId, cancellationToken);
}

/// <summary>
/// Reads publish readiness from the catalog.
/// </summary>
/// <remarks>
/// Ticket types and slots arrive later in M2. Until their tables exist this reports a product as
/// having none, which makes <c>POST /products/{id}/publish</c> correctly refuse with
/// PRODUCT_NOT_SELLABLE_NO_TICKET_TYPES rather than publishing something unsellable. The
/// counts become real when those slices land, with no change needed here beyond the queries.
/// </remarks>
/// <param name="context">The write-side context.</param>
internal sealed class ProductReadinessReader(TicketingDbContext context) : IProductReadinessReader
{
    /// <inheritdoc />
    public Task<ProductReadiness> GetAsync(
        Guid productId,
        DateTimeOffset asOf,
        CancellationToken cancellationToken)
    {
        // Referenced so the signature stays honest about what this will query; the context is
        // already scoped to the caller's organization by the global filter.
        _ = context;
        _ = productId;
        _ = asOf;
        _ = cancellationToken;

        return Task.FromResult(new ProductReadiness(
            TicketTypeCount: 0,
            EveryTicketTypeHasAPrice: false,
            FutureSlotCount: 0));
    }
}
