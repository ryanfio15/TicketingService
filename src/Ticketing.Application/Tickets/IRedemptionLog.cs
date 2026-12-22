using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>Scan audit rows (docs/design/phase1.md section 10).</summary>
public interface IRedemptionLog
{
    /// <summary>Stages a scan for the current transaction.</summary>
    /// <param name="redemption">The scan to record.</param>
    void Add(Redemption redemption);

    /// <summary>Finds a ticket's first accepted scan.</summary>
    /// <param name="ticketId">The ticket.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The first admission, or null when it has never been admitted.</returns>
    /// <remarks>
    /// What <c>AlreadyRedeemed</c> reports back. Cross-tenant, like the statement itself: the
    /// scan is resolved from a code and a venue, not from a tenant the caller asserted.
    /// </remarks>
    Task<Redemption?> FindFirstAcceptedAsync(Guid ticketId, CancellationToken cancellationToken);
}
