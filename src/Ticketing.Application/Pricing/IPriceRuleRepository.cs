using Ticketing.Domain.Pricing;

namespace Ticketing.Application.Pricing;

/// <summary>Pricing rule persistence.</summary>
public interface IPriceRuleRepository
{
    /// <summary>Stages a new rule for insert.</summary>
    /// <param name="rule">The rule to add.</param>
    void Add(PriceRule rule);

    /// <summary>Removes a rule.</summary>
    /// <param name="rule">The rule to delete.</param>
    /// <remarks>
    /// A hard delete, unlike orders and tickets. A pricing rule is configuration rather than a
    /// record of something that happened, and prices are frozen onto <c>OrderLine</c> at checkout
    /// (invariant 4), so deleting one cannot change what anybody was charged. The audit row
    /// records that it existed and who removed it.
    /// </remarks>
    void Remove(PriceRule rule);

    /// <summary>Loads one rule for modification.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The rule id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked rule, or null when it does not exist on that product.</returns>
    Task<PriceRule?> GetAsync(Guid productId, Guid id, CancellationToken cancellationToken);

    /// <summary>Lists a product's rules, newest configuration first.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Every rule on the product, active or not.</returns>
    Task<IReadOnlyList<PriceRule>> ListAsync(Guid productId, CancellationToken cancellationToken);

    /// <summary>Loads the rules a quote should run.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The product's active rules, untracked.</returns>
    /// <remarks>
    /// Untracked and active-only: this is the read every quote makes, and a quote never writes.
    /// Spec section 7 caches this per product and rule-set version; the cache is not built yet, so
    /// this is one indexed read per quote.
    /// </remarks>
    Task<IReadOnlyList<PriceRule>> ListActiveAsync(
        Guid productId,
        CancellationToken cancellationToken);
}
