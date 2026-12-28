namespace Ticketing.Application.Sharding;

/// <summary>
/// Points the current unit of work at the database holding the data it needs
/// (docs/design/phase2-scale-out.md section 4).
/// </summary>
/// <remarks>
/// A unit of work starts on the control database and works on one shard at a time. With a single
/// database configured every method is a no-op, which is how the system ran before shards existed.
/// </remarks>
public interface IShardRouter
{
    /// <summary>Continues on the shard holding an id.</summary>
    /// <param name="id">An id naming its slice, such as a slot, cart, order or ticket.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// A task. An id naming a slice that does not exist stays on the control database, where looking
    /// it up finds nothing.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Unsaved changes would be left behind. They belong to the shard being left.
    /// </exception>
    Task RouteToAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Continues on the shard holding a record whose key does not name a slice.
    /// </summary>
    /// <param name="record">What to look for.</param>
    /// <param name="key">Its key.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>False when no shard has it, in which case nothing moved.</returns>
    /// <remarks>Asks every shard, so it is for rare lookups only.</remarks>
    Task<bool> RouteToHolderAsync(
        ShardRecord record,
        string key,
        CancellationToken cancellationToken);

    /// <summary>Whether an id's data is on the shard currently in use.</summary>
    /// <param name="id">An id naming its slice.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it can be used in the same transaction.</returns>
    Task<bool> IsHereAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a slice on the shard holding the fewest and continues there.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The slice number, for the ids of what goes into it.</returns>
    Task<int> PlaceNewSliceAsync(CancellationToken cancellationToken);
}

/// <summary>Records that can be found without knowing their slice.</summary>
public enum ShardRecord
{
    /// <summary>A ticket, by the code typed at a gate.</summary>
    TicketCode,

    /// <summary>A payment, by the provider's reference.</summary>
    PaymentRef,

    /// <summary>A partner webhook delivery, by id.</summary>
    WebhookDelivery,

    /// <summary>A reconciliation finding, by id.</summary>
    ReconciliationFinding,
}
