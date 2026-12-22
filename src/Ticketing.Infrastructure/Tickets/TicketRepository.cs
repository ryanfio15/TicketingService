using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Tickets;

/// <summary>EF Core persistence for issued admissions.</summary>
/// <param name="context">The unit of work for the current request or job.</param>
internal sealed class TicketRepository(TicketingDbContext context) : ITicketRepository
{
    /// <inheritdoc />
    public void Add(Ticket ticket) => context.Tickets.Add(ticket);

    /// <inheritdoc />
    public Task<Ticket?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Tickets.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Ticket>> ListByOrderAsync(
        Guid orderId,
        CancellationToken cancellationToken) =>
        await context.Tickets
            .Where(t => t.OrderId == orderId)
            .OrderBy(t => t.IssuedAt)
            .ThenBy(t => t.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Ticket>> ListByOrderCrossTenantAsync(
        Guid orderId,
        CancellationToken cancellationToken) =>
        await context.Tickets
            .IgnoreQueryFilters()
            .Where(t => t.OrderId == orderId)
            .OrderBy(t => t.IssuedAt)
            .ThenBy(t => t.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}
