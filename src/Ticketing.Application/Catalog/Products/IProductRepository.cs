using Ticketing.Domain.Catalog;

namespace Ticketing.Application.Catalog.Products;

/// <summary>Persistence for the <see cref="Product"/> aggregate.</summary>
public interface IProductRepository
{
    /// <summary>Stages a new product for insert.</summary>
    /// <param name="product">The product to add.</param>
    void Add(Product product);

    /// <summary>Loads a product for modification.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked product, or null when it does not exist in this organization.</returns>
    Task<Product?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads one page of products, ordered by id.</summary>
    /// <param name="venueId">Restrict to one venue, or null for all.</param>
    /// <param name="status">Restrict to one lifecycle state, or null for all.</param>
    /// <param name="afterId">Exclusive lower bound from the cursor, or null to start.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Up to <paramref name="limit"/> products.</returns>
    Task<IReadOnlyList<Product>> ListAsync(
        Guid? venueId,
        ProductStatus? status,
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Whether a venue exists in the caller's organization.</summary>
    /// <param name="venueId">The venue id to check.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the venue exists and the caller may use it.</returns>
    Task<bool> VenueExistsAsync(Guid venueId, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the cross-aggregate facts that the publish decision depends on.
/// </summary>
/// <remarks>
/// Separate from <see cref="IProductRepository"/> because it reads ticket types and slots, which
/// are different aggregates. The product decides whether it may publish; this only supplies the
/// facts, so the rule stays in the domain (spec section 12.6).
/// </remarks>
public interface IProductReadinessReader
{
    /// <summary>Gathers publish readiness for one product.</summary>
    /// <param name="productId">The product being published.</param>
    /// <param name="asOf">
    /// The moment "future" is measured from. Passed in rather than read from the clock so the
    /// decision is reproducible in tests (CLAUDE.md).
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the catalog knows about the product's completeness.</returns>
    Task<ProductReadiness> GetAsync(
        Guid productId,
        DateTimeOffset asOf,
        CancellationToken cancellationToken);
}
