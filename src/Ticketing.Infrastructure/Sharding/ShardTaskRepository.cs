using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Sharding;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Sharding;

/// <inheritdoc />
/// <param name="context">The current shard.</param>
internal sealed class ShardTaskRepository(TicketingDbContext context) : IShardTaskRepository
{
    private const int UniqueViolation = 2601;
    private const int DuplicateKey = 2627;

    /// <inheritdoc />
    public void Add(ShardTask task) => context.ShardTasks.Add(task);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ShardTask>> ListByOrderAsync(
        Guid orderId,
        CancellationToken cancellationToken) =>
        await context.ShardTasks
            .IgnoreQueryFilters()
            .Where(t => t.OrderId == orderId)
            .OrderBy(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ListDueOrdersAsync(
        DateTimeOffset asOf,
        int limit,
        CancellationToken cancellationToken) =>
        await context.ShardTasks
            .IgnoreQueryFilters()
            .Where(t => t.CompletedAt == null && t.NextAttemptAt <= asOf)
            .GroupBy(t => t.OrderId)
            .OrderBy(waiting => waiting.Min(t => t.NextAttemptAt))
            .Select(waiting => waiting.Key)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<ShardTaskReceipt?> FindReceiptAsync(
        Guid taskId,
        CancellationToken cancellationToken) =>
        context.ShardTaskReceipts
            .AsNoTracking()
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == taskId, cancellationToken);

    /// <inheritdoc />
    public async Task<ShardTaskReceipt?> CommitAsync(
        ShardTaskReceipt receipt,
        Func<CancellationToken, Task<bool>> change,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(change);

        context.ShardTaskReceipts.Add(receipt);

        bool committed;

        try
        {
            committed = await context.Database.CreateExecutionStrategy().ExecuteAsync(
                async token =>
                {
                    await using var transaction = await context.Database
                        .BeginTransactionAsync(token)
                        .ConfigureAwait(false);

                    // The receipt goes first. A second process with the same task waits here, on the
                    // key, until the first has committed, and then fails instead of selling again.
                    //
                    // Not accepted until the commit, so a retry writes the same changes again.
                    await context
                        .SaveChangesAsync(acceptAllChangesOnSuccess: false, token)
                        .ConfigureAwait(false);

                    if (!await change(token).ConfigureAwait(false))
                    {
                        return false;
                    }

                    await transaction.CommitAsync(token).ConfigureAwait(false);

                    return true;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException
        {
            Number: UniqueViolation or DuplicateKey
        })
        {
            context.ChangeTracker.Clear();

            // Null here means some other key was violated, which is a bug and not a repeated task.
            var first = await FindReceiptAsync(receipt.Id, cancellationToken).ConfigureAwait(false);

            if (first is null)
            {
                throw;
            }

            return first;
        }

        // Saved or undone, none of it is this context's to save again.
        context.ChangeTracker.Clear();

        return committed ? receipt : null;
    }
}
