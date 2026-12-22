using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>Persistence for refunds (docs/design/phase1.md section 11).</summary>
public interface IRefundRepository
{
    /// <summary>Stages a refund for the current transaction.</summary>
    /// <param name="refund">The refund to add.</param>
    void Add(Refund refund);

    /// <summary>Loads one refund for the caller's organization.</summary>
    /// <param name="id">The refund id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked refund, or null when it is not this organization's.</returns>
    Task<Refund?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Lists an order's refunds, oldest first.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its refunds, or empty when it has none.</returns>
    Task<IReadOnlyList<Refund>> ListByOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Lists refunds the provider refused, for the finance queue.</summary>
    /// <param name="limit">Most rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Failed refunds, oldest first.</returns>
    /// <remarks>
    /// Spec section 11: "A failed refund goes to a finance queue; the tickets stay invalid
    /// because money is owed, not tickets." This is that queue.
    /// </remarks>
    Task<IReadOnlyList<Refund>> ListFailedAsync(int limit, CancellationToken cancellationToken);
}

/// <summary>What the current caller's role may approve (docs/design/phase1.md section 11).</summary>
/// <remarks>
/// A port rather than a service so the rule lives in the API layer, where roles are known, while
/// the refund use case stays testable without a principal. Spec section 11: "Support can override
/// within their amount limit; Finance has no limit."
/// </remarks>
public interface IRefundAuthority
{
    /// <summary>Whether the caller may approve a refund of this size.</summary>
    /// <param name="amount">The amount going back to the buyer.</param>
    /// <returns>True when their role reaches it.</returns>
    bool MayApprove(decimal amount);
}
