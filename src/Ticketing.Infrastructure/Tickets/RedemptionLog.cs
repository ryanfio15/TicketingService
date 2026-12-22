using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Tickets;

/// <summary>EF Core persistence for scan audit rows.</summary>
/// <param name="context">The unit of work for the current request.</param>
internal sealed class RedemptionLog(TicketingDbContext context) : IRedemptionLog
{
    /// <inheritdoc />
    public void Add(Redemption redemption) => context.Redemptions.Add(redemption);

    /// <inheritdoc />
    public Task<Redemption?> FindFirstAcceptedAsync(
        Guid ticketId,
        CancellationToken cancellationToken) =>
        context.Redemptions
            .AsNoTracking()
            .Where(r => r.TicketId == ticketId
                && r.Result == RedemptionResult.Accepted
                && !r.DryRun)
            .OrderBy(r => r.ScannedAt)
            .FirstOrDefaultAsync(cancellationToken);
}
