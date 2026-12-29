using Ticketing.Application.Sharding;

namespace Ticketing.Application.Inventory;

/// <summary>Holds of an order or cart, each on the database of its own event.</summary>
/// <param name="inventory">The holds on the current shard.</param>
/// <param name="router">Says whether a slot is on it.</param>
/// <param name="shards">Reaches the ones that are not.</param>
public sealed class EventHolds(
    IInventoryRepository inventory,
    IShardRouter router,
    IShardRunner shards)
{
    /// <summary>Reads a hold.</summary>
    /// <param name="slotId">The slot it is on.</param>
    /// <param name="holdId">The hold.</param>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The hold, or null when there is none.</returns>
    public Task<HoldSnapshot?> FindAsync(
        Guid slotId,
        Guid holdId,
        Guid organizationId,
        CancellationToken cancellationToken) =>
        OnShardOfAsync(
            slotId,
            (holds, token) => holds.FindHoldAsync(holdId, organizationId, token),
            cancellationToken);

    /// <summary>Extends a hold once.</summary>
    /// <param name="slotId">The slot it is on.</param>
    /// <param name="holdId">The hold.</param>
    /// <param name="expiresAt">The new expiry.</param>
    /// <param name="asOf">The current time.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it was extended.</returns>
    public Task<bool> ExtendAsync(
        Guid slotId,
        Guid holdId,
        DateTimeOffset expiresAt,
        DateTimeOffset asOf,
        CancellationToken cancellationToken) =>
        OnShardOfAsync(
            slotId,
            (holds, token) => holds.ExtendHoldAsync(holdId, expiresAt, asOf, token),
            cancellationToken);

    /// <summary>Puts a hold's units back on sale.</summary>
    /// <param name="slotId">The slot it is on.</param>
    /// <param name="holdId">The hold.</param>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it was active until now.</returns>
    public Task<bool> ReleaseAsync(
        Guid slotId,
        Guid holdId,
        Guid organizationId,
        CancellationToken cancellationToken) =>
        OnShardOfAsync(
            slotId,
            (holds, token) => holds.ReleaseHoldAsync(holdId, organizationId, token),
            cancellationToken);

    /// <summary>Puts a hold's units back on sale, or leaves that to the clean-up of expired holds.</summary>
    /// <param name="slotId">The slot it is on.</param>
    /// <param name="holdId">The hold.</param>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <remarks>
    /// For a caller whose own work is done: another database being down must not turn that into an error.
    /// </remarks>
    public async Task TryReleaseAsync(
        Guid slotId,
        Guid holdId,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        try
        {
            await ReleaseAsync(slotId, holdId, organizationId, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The hold expires by itself.
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
        }
    }

    private async Task<T> OnShardOfAsync<T>(
        Guid slotId,
        Func<IInventoryRepository, CancellationToken, Task<T>> work,
        CancellationToken cancellationToken) =>
        await router.IsHereAsync(slotId, cancellationToken).ConfigureAwait(false)
            ? await work(inventory, cancellationToken).ConfigureAwait(false)
            : await shards.RunNearAsync(slotId, work, cancellationToken).ConfigureAwait(false);
}
