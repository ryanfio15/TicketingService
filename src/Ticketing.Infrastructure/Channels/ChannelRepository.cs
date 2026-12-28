using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Channels;
using Ticketing.Domain.Channels;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Channels;

/// <summary>
/// EF Core implementation of <see cref="IChannelRepository"/>.
/// </summary>
/// <remarks>
/// The administration queries run through <see cref="TicketingDbContext"/>'s global query filter,
/// so organization scoping is applied whether or not this code remembers to.
/// <see cref="FindPolicyAsync"/> is the one exception and says so in its own query: it serves
/// callers that have no ambient tenant, so it binds the organization the caller passed and
/// keeps the guard in the <c>WHERE</c> clause rather than dropping it.
/// </remarks>
/// <param name="context">The write-side context.</param>
/// <param name="shards">Asks every shard, for lists that span events.</param>
internal sealed class ChannelRepository(
    TicketingDbContext context,
    ShardFanOut shards) : IChannelRepository
{
    /// <inheritdoc />
    public void Add(Channel channel) => context.Channels.Add(channel);

    /// <inheritdoc />
    public Task<Channel?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Channels.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Channel>> ListAsync(
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = context.Channels.AsNoTracking();

        // Seek rather than skip, as every other listing does (ADR 0001).
        if (afterId is not null)
        {
            query = query.Where(c => c.Id > afterId.Value);
        }

        return await query
            .OrderBy(c => c.Id)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> CodeExistsAsync(
        string code,
        Guid? excludingId,
        CancellationToken cancellationToken) =>
        context.Channels
            .AsNoTracking()
            .Where(c => c.Code == code)
            .Where(c => excludingId == null || c.Id != excludingId.Value)
            .AnyAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<Guid>> ExistingProductIdsAsync(
        IReadOnlyCollection<Guid> productIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(productIds);

        if (productIds.Count == 0)
        {
            return [];
        }

        var ids = productIds.Distinct().ToArray();

        // Products are on the shards; the channel naming them is in the control database.
        var found = await shards
            .QueryAsync(
                (shard, token) => shard.Products
                    .AsNoTracking()
                    .Where(p => ids.Contains(p.Id))
                    .Select(p => p.Id)
                    .ToListAsync(token),
                cancellationToken)
            .ConfigureAwait(false);

        return [.. found.SelectMany(page => page)];
    }

    /// <inheritdoc />
    public Task<bool> PartnerHasOtherChannelAsync(
        Guid partnerId,
        Guid channelId,
        CancellationToken cancellationToken) =>
        context.Channels
            .AsNoTracking()
            .AnyAsync(c => c.PartnerId == partnerId && c.Id != channelId, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> HasOrdersAsync(Guid channelId, CancellationToken cancellationToken)
    {
        var answers = await shards
            .QueryAsync(
                (shard, token) => shard.Orders
                    .AsNoTracking()
                    .AnyAsync(o => o.ChannelId == channelId, token),
                cancellationToken)
            .ConfigureAwait(false);

        return answers.Contains(true);
    }

    /// <inheritdoc />
    public async Task<ChannelPolicy?> FindPolicyAsync(
        Guid organizationId,
        Guid channelId,
        CancellationToken cancellationToken)
    {
        // Deliberately cross-tenant in its filter and explicitly scoped in its WHERE. The callers
        // include paths with no ambient tenant, where the global filter would bind Guid.Empty and
        // match nothing -- reported as "no such channel", which on the selling path means every
        // sale refused (ADR 0007, and the M4 and M5 instances of the same mistake).
        var channel = await context.Channels
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(c => c.OrganizationId == organizationId && c.Id == channelId)
            .Select(c => new
            {
                c.Id,
                c.Code,
                c.Type,
                c.Status,
                c.PaymentMode,
                c.CatalogMode,
                ProductIds = c.Catalog.Select(entry => entry.ProductId).ToList(),
                c.SalesWindowOffsetMinutes,
                c.MaxTicketsPerOrder,
                c.HoldMinutesOverride,
                c.RateLimitTier,
                c.PartnerId,
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return channel is null
            ? null
            : new ChannelPolicy(
                channel.Id,
                channel.Code,
                channel.Type,
                channel.Status,
                channel.PaymentMode,
                channel.CatalogMode,
                channel.ProductIds,
                channel.SalesWindowOffsetMinutes,
                channel.MaxTicketsPerOrder,
                channel.HoldMinutesOverride,
                channel.RateLimitTier,
                channel.PartnerId);
    }
}
