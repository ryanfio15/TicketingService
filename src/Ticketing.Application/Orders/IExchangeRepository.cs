using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>Persistence for exchanges (docs/design/phase1.md section 11).</summary>
public interface IExchangeRepository
{
    /// <summary>Stages an exchange for the current transaction.</summary>
    /// <param name="exchange">The exchange to add.</param>
    void Add(Exchange exchange);

    /// <summary>Makes the next commit fail if another process saved the exchange since it was loaded.</summary>
    /// <param name="exchange">A tracked exchange that may have no change of its own.</param>
    void MarkChanged(Exchange exchange);

    /// <summary>Loads one exchange for the caller's organization.</summary>
    /// <param name="id">The exchange id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked exchange, or null.</returns>
    Task<Exchange?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Loads one exchange without the tenant filter.</summary>
    /// <param name="id">The exchange id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked exchange, or null.</returns>
    /// <remarks>
    /// For the provider webhook, which learns the organization from the payment rather than from
    /// a token, and for the worker's abandonment sweep (ADR 0007).
    /// </remarks>
    Task<Exchange?> GetCrossTenantAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Lists exchanges still waiting for payment past a cutoff.</summary>
    /// <param name="awaitingSince">Exchanges created before this are stale.</param>
    /// <param name="limit">Most rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Stale exchanges, oldest first.</returns>
    /// <remarks>
    /// Cross-tenant, like every other worker scan. An exchange nobody pays for holds units on the
    /// target slot, so leaving it would make those seats unsellable for as long as the row exists.
    /// Leaves out orders with unfinished tasks: an exchange that is being carried out is not waiting for
    /// payment, and must not be given up.
    /// </remarks>
    Task<IReadOnlyList<Exchange>> ListStaleAwaitingPaymentAsync(
        DateTimeOffset awaitingSince,
        int limit,
        CancellationToken cancellationToken);
}
