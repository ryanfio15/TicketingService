namespace Ticketing.Application.Inventory;

/// <summary>
/// Short-lived cache in front of availability reads (docs/design/phase1.md section 6).
/// </summary>
/// <remarks>
/// <para>
/// Spec section 6: availability "is served from Redis with a 2-second TTL. Each inventory change
/// also publishes an event that evicts the key. Reads hit SQL at most about once every 2 seconds
/// per slot, however many shoppers are browsing."
/// </para>
/// <para>
/// Caching an availability count is only defensible because the count is advisory in the first
/// place. The hold statement is the authority, so a reader seeing a two-second-old number is in
/// the same position as one seeing a number that went stale the instant it was read — which is
/// every reader. Nothing branches on this cache; it exists so a hot slot does not turn every
/// browser into a database query.
/// </para>
/// <para>
/// Eviction on write is what keeps the staleness bounded in the direction that matters. A slot
/// selling out is the change buyers most need to see, and waiting out the TTL would keep offering
/// units that are gone.
/// </para>
/// </remarks>
public interface IAvailabilityCache
{
    /// <summary>Reads a cached snapshot.</summary>
    /// <param name="slotId">The slot.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The cached counts, or null on a miss.</returns>
    /// <remarks>
    /// Returns null rather than throwing when the cache is unreachable. Availability must survive
    /// Redis being down — degraded to a SQL read per request is slower, but a cache outage that
    /// took the sales path with it would be a worse failure than the one it was avoiding.
    /// </remarks>
    Task<AvailabilityResponse?> GetAsync(Guid slotId, CancellationToken cancellationToken);

    /// <summary>Stores a snapshot for the configured TTL.</summary>
    /// <param name="availability">The counts to cache.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task SetAsync(AvailabilityResponse availability, CancellationToken cancellationToken);

    /// <summary>Drops a slot's cached snapshot.</summary>
    /// <param name="slotId">The slot whose inventory changed.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task EvictAsync(Guid slotId, CancellationToken cancellationToken);
}
