using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Partners;
using Ticketing.Domain.Partners;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Partners;

/// <summary>
/// EF Core implementation of <see cref="IPartnerRepository"/>.
/// </summary>
/// <param name="context">The write-side context.</param>
internal sealed class PartnerRepository(TicketingDbContext context) : IPartnerRepository
{
    /// <inheritdoc />
    public void Add(Partner partner) => context.Partners.Add(partner);

    /// <inheritdoc />
    public Task<Partner?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Partners.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Partner>> ListAsync(
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = context.Partners.AsNoTracking();

        if (afterId is not null)
        {
            query = query.Where(p => p.Id > afterId.Value);
        }

        return await query
            .OrderBy(p => p.Id)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Guid?> FindChannelIdAsync(Guid partnerId, CancellationToken cancellationToken)
    {
        // The partner's channel is the Channels module's own record of it. Reading it rather than
        // storing a copy means a channel reassignment cannot leave a stale claim on a token.
        var ids = await context.Channels
            .AsNoTracking()
            .Where(c => c.PartnerId == partnerId)
            .Select(c => c.Id)
            .Take(2)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Exactly one is the expected case. More than one means somebody assigned two channels to
        // one partner, and guessing which the token should carry would be worse than carrying
        // none: the partner would sell against an allotment nobody intended.
        return ids.Count == 1 ? ids[0] : null;
    }

    /// <inheritdoc />
    public async Task<WebhookSubscription?> FindWebhookAsync(
        Guid organizationId,
        Guid partnerId,
        CancellationToken cancellationToken)
    {
        // Explicitly scoped and deliberately filter-free: the caller is the worker dispatching
        // deliveries, which has no ambient tenant. Binding Guid.Empty from the filter would
        // match nothing and read as "this partner has no webhook" (ADR 0007).
        var row = await context.Partners
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(p => p.OrganizationId == organizationId
                && p.Id == partnerId
                && p.WebhookUrl != null
                && p.WebhookSecretCiphertext != null)
            .Select(p => new { p.Id, p.WebhookUrl, p.WebhookSecretCiphertext })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return row is null
            ? null
            : new WebhookSubscription(row.Id, row.WebhookUrl!, row.WebhookSecretCiphertext!);
    }
}
