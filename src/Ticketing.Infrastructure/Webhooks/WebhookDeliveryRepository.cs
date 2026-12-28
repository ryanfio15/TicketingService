using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Webhooks;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Partners;
using Ticketing.Domain.Webhooks;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Webhooks;

/// <summary>
/// EF Core implementation of <see cref="IWebhookDeliveryRepository"/>.
/// </summary>
/// <remarks>
/// Every query here is deliberately cross-tenant and says so, because the callers are worker jobs
/// with no ambient organization. The tenant is carried on each row and comes back out on the
/// aggregate, so nothing downstream has to guess (ADR 0007).
/// </remarks>
/// <param name="context">The write-side context.</param>
/// <param name="shards">Asks every shard, for lists that span events.</param>
internal sealed class WebhookDeliveryRepository(
    TicketingDbContext context,
    ShardFanOut shards)
    : IWebhookDeliveryRepository
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxMessage>> ListAwaitingFanOutAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        var deliverable = WebhookEventTypes.All.ToArray();

        return await context.OutboxMessages
            .IgnoreQueryFilters()
            .Where(m => m.WebhooksFannedOutAt == null && deliverable.Contains(m.Type))
            .OrderBy(m => m.OccurredAt)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WebhookSubscriber>> ListSubscribersAsync(
        Guid organizationId,
        EventAudience audience,
        CancellationToken cancellationToken)
    {
        if (audience.IsEmpty)
        {
            return [];
        }

        var channels = context.Channels
            .IgnoreQueryFilters()
            .Where(c => c.OrganizationId == organizationId && c.PartnerId != null);

        if (audience.SlotId is { } slotId)
        {
            // Every channel that ever confirmed a sale for the slot, whatever has happened to the
            // order since: a cancelled slot's orders may already be refunded by the time this runs.
            channels = channels.Where(c => context.Orders
                .IgnoreQueryFilters()
                .Any(o => o.OrganizationId == organizationId
                    && o.ChannelId == c.Id
                    && o.ConfirmedAt != null
                    && o.Lines.Any(l => l.SlotId == slotId)));
        }
        else
        {
            channels = channels.Where(c => c.Id == audience.ChannelId);
        }

        var rows = await context.Partners
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(p => p.OrganizationId == organizationId
                && p.WebhookUrl != null
                && p.Status != PartnerStatus.Suspended
                && channels.Any(c => c.PartnerId == p.Id))
            .Select(p => new { p.Id, p.WebhookUrl })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .Select(row => new WebhookSubscriber(row.Id, row.WebhookUrl!))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<(Guid PartnerId, Guid OutboxMessageId)>> ListExistingAsync(
        IReadOnlyCollection<Guid> partnerIds,
        IReadOnlyCollection<Guid> outboxMessageIds,
        CancellationToken cancellationToken)
    {
        if (partnerIds.Count == 0)
        {
            return new HashSet<(Guid, Guid)>();
        }

        var rows = await context.WebhookDeliveries
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(d => partnerIds.Contains(d.PartnerId)
                && outboxMessageIds.Contains(d.OutboxMessageId))
            .Select(d => new { d.PartnerId, d.OutboxMessageId })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(row => (row.PartnerId, row.OutboxMessageId)).ToHashSet();
    }

    /// <inheritdoc />
    public Task SaveFanOutAsync(
        IReadOnlyCollection<WebhookDelivery> deliveries,
        CancellationToken cancellationToken)
    {
        context.WebhookDeliveries.AddRange(deliveries);

        return context.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WebhookDelivery>> ListDueAsync(
        DateTimeOffset now,
        int limit,
        int partnerLimit,
        CancellationToken cancellationToken) =>
        await context.Partners
            .IgnoreQueryFilters()
            .SelectMany(p => context.WebhookDeliveries
                .Where(d => d.OrganizationId == p.OrganizationId
                    && d.PartnerId == p.Id
                    && d.Status == WebhookDeliveryStatus.Pending
                    && d.NextAttemptAt <= now)
                .OrderBy(d => d.CreatedAt)
                .Take(partnerLimit))
            .OrderBy(d => d.NextAttemptAt)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task SaveAttemptsAsync(CancellationToken cancellationToken) =>
        context.SaveChangesAsync(cancellationToken);
    /// <inheritdoc />
    public Task<WebhookDelivery?> GetAsync(
        Guid organizationId,
        Guid deliveryId,
        CancellationToken cancellationToken) =>
        context.WebhookDeliveries
            .IgnoreQueryFilters()
            .Where(d => d.OrganizationId == organizationId && d.Id == deliveryId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<WebhookDelivery>> ListForPartnerAsync(
        Guid organizationId,
        Guid partnerId,
        WebhookDeliveryStatus? status,
        int limit,
        CancellationToken cancellationToken)
    {
        var pages = await shards
            .QueryAsync(
                async (shard, token) =>
                {
                    var query = shard.WebhookDeliveries
                        .AsNoTracking()
                        .IgnoreQueryFilters()
                        .Where(d => d.OrganizationId == organizationId && d.PartnerId == partnerId);

                    if (status is { } wanted)
                    {
                        query = query.Where(d => d.Status == wanted);
                    }

                    return await query
                        .OrderByDescending(d => d.CreatedAt)
                        .Take(limit)
                        .ToListAsync(token)
                        .ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);

        // Each shard's page is already in this order, so one page of the merged list is certain to be
        // among them.
        return [.. pages
            .SelectMany(page => page)
            .OrderByDescending(delivery => delivery.CreatedAt)
            .Take(limit)];
    }
}
