using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Pricing;
using Ticketing.Domain.Pricing;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Pricing;

/// <summary>EF Core implementation of <see cref="IPriceRuleRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class PriceRuleRepository(TicketingDbContext context) : IPriceRuleRepository
{
    /// <inheritdoc />
    public void Add(PriceRule rule) => context.PriceRules.Add(rule);

    /// <inheritdoc />
    public void Remove(PriceRule rule) => context.PriceRules.Remove(rule);

    /// <inheritdoc />
    public Task<PriceRule?> GetAsync(Guid productId, Guid id, CancellationToken cancellationToken) =>
        context.PriceRules.FirstOrDefaultAsync(
            r => r.Id == id && r.ProductId == productId,
            cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PriceRule>> ListAsync(
        Guid productId,
        CancellationToken cancellationToken) =>
        await context.PriceRules
            .AsNoTracking()
            .Where(r => r.ProductId == productId)
            .OrderBy(r => r.Stage)
            .ThenBy(r => r.Priority)
            .ThenBy(r => r.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PriceRule>> ListActiveAsync(
        Guid productId,
        CancellationToken cancellationToken) =>
        await context.PriceRules
            .AsNoTracking()
            .Where(r => r.ProductId == productId && r.IsActive)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}
