using Ticketing.Domain.Sharding;

namespace Ticketing.Application.Sharding;

/// <summary>Tasks an order's database asks of others, and the receipts they keep.</summary>
/// <remarks>Reads cross tenants: the worker and payment webhooks have none.</remarks>
public interface IShardTaskRepository
{
    /// <summary>Stages a new task.</summary>
    /// <param name="task">The task.</param>
    void Add(ShardTask task);

    /// <summary>Lists an order's tasks, oldest first.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its tasks.</returns>
    Task<IReadOnlyList<ShardTask>> ListByOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Finds orders on this shard with unfinished tasks that are due.</summary>
    /// <param name="asOf">The current time.</param>
    /// <param name="limit">Most orders to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The order ids, the longest waiting first.</returns>
    Task<IReadOnlyList<Guid>> ListDueOrdersAsync(
        DateTimeOffset asOf,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Finds the receipt for a task carried out on this shard.</summary>
    /// <param name="taskId">The task.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The receipt, or null when the task was not carried out here.</returns>
    Task<ShardTaskReceipt?> FindReceiptAsync(Guid taskId, CancellationToken cancellationToken);

    /// <summary>
    /// Commits a receipt, everything else staged, and one last change, in one transaction.
    /// </summary>
    /// <param name="receipt">The receipt.</param>
    /// <param name="change">Runs inside the transaction. Answering false undoes everything.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The receipt now stored, which is another process's when that one was first, or null when
    /// <paramref name="change"/> answered false.
    /// </returns>
    Task<ShardTaskReceipt?> CommitAsync(
        ShardTaskReceipt receipt,
        Func<CancellationToken, Task<bool>> change,
        CancellationToken cancellationToken);
}
