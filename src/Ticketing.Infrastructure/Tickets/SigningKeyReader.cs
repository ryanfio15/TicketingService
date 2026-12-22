using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Tickets;

/// <summary>Reads an organization's public verification keys (ADR 0008).</summary>
/// <param name="context">The write-side context, read-only here.</param>
internal sealed class SigningKeyReader(TicketingDbContext context) : ISigningKeyReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<OrganizationSigningKey>> ListForOrganizationAsync(
        Guid organizationId,
        CancellationToken cancellationToken) =>
        await context.OrganizationSigningKeys
            .AsNoTracking()
            // Cross-tenant because a gate token carries a venue rather than an organization, and
            // the organization is supplied by the caller that already resolved the slot.
            .IgnoreQueryFilters()
            .Where(k => k.OrganizationId == organizationId)
            .OrderByDescending(k => k.CreatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}
