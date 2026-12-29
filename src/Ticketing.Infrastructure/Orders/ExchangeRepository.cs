using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Orders;
using Ticketing.Domain.Orders;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Orders;

/// <summary>EF Core persistence for exchanges.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class ExchangeRepository(TicketingDbContext context) : IExchangeRepository
{
    /// <inheritdoc />
    public void Add(Exchange exchange) => context.Exchanges.Add(exchange);

    /// <inheritdoc />
    public void MarkChanged(Exchange exchange)
    {
        var entry = context.Entry(exchange);

        if (entry.State == EntityState.Unchanged)
        {
            entry.Property(e => e.Status).IsModified = true;
        }
    }

    /// <inheritdoc />
    public Task<Exchange?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Exchanges.FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<Exchange?> GetCrossTenantAsync(Guid id, CancellationToken cancellationToken) =>
        context.Exchanges
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(e => e.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Exchange>> ListStaleAwaitingPaymentAsync(
        DateTimeOffset awaitingSince,
        int limit,
        CancellationToken cancellationToken) =>
        await context.Exchanges
            .IgnoreQueryFilters()
            .Where(e => e.Status == ExchangeStatus.AwaitingPayment && e.CreatedAt < awaitingSince)
            .Where(e => !context.ShardTasks.IgnoreQueryFilters()
                .Any(t => t.OrderId == e.OrderId && t.CompletedAt == null))
            .OrderBy(e => e.CreatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}
