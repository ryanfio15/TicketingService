using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Domain.Catalog;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Catalog;

/// <summary>EF Core implementation of <see cref="ITicketTypeRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class TicketTypeRepository(TicketingDbContext context) : ITicketTypeRepository
{
    /// <inheritdoc />
    public void Add(TicketType ticketType) => context.TicketTypes.Add(ticketType);

    /// <inheritdoc />
    public Task<TicketType?> GetAsync(Guid productId, Guid id, CancellationToken cancellationToken) =>
        context.TicketTypes.FirstOrDefaultAsync(
            t => t.Id == id && t.ProductId == productId,
            cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TicketType>> ListAsync(
        Guid productId,
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = context.TicketTypes.AsNoTracking().Where(t => t.ProductId == productId);

        if (afterId is not null)
        {
            query = query.Where(t => t.Id > afterId.Value);
        }

        return await query
            .OrderBy(t => t.Id)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> CodeExistsAsync(Guid productId, string code, CancellationToken cancellationToken) =>
        context.TicketTypes
            .AsNoTracking()
            .AnyAsync(t => t.ProductId == productId && t.Code == code, cancellationToken);
}
