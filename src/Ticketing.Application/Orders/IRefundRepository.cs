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

    /// <summary>
    /// Refunds still <c>Pending</c> since before a cutoff, across every tenant.
    /// </summary>
    /// <param name="olderThan">Only refunds created before this instant.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Refunds that were committed but never reached the provider.</returns>
    /// <remarks>
    /// The queue M5 recorded as missing. <see cref="ListFailedAsync"/> finds refunds the provider
    /// <em>refused</em>; a refund still pending because the host died between the commit and the
    /// call was in no queue at all, and the order already reads as refunded so nothing else would
    /// look. Cross-tenant for the same reason the failed queue is.
    /// </remarks>
    Task<IReadOnlyList<Refund>> ListPendingOlderThanAsync(
        DateTimeOffset olderThan,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>The provider's payment reference for an order, if it has one.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The reference, or null.</returns>
    /// <remarks>
    /// Needed by the stuck-refund sweep, which has no tenant and so cannot go through the
    /// payment repository's tenant-scoped reads.
    /// </remarks>
    Task<string?> FindProviderRefAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Commits a change to one refund.</summary>
    /// <param name="refund">The refund, already updated.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task SaveAsync(Refund refund, CancellationToken cancellationToken);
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
