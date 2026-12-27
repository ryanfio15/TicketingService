using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Ticketing.Application.Webhooks;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Partners;
using Ticketing.Domain.Webhooks;
using Ticketing.Infrastructure.Persistence;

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
/// <param name="logger">Diagnostics.</param>
internal sealed partial class WebhookDeliveryRepository(
    TicketingDbContext context,
    ILogger<WebhookDeliveryRepository> logger) : IWebhookDeliveryRepository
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
    public async Task<int> AddFanOutAsync(
        OutboxMessage message,
        IReadOnlyCollection<WebhookDelivery> deliveries,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(deliveries);

        context.WebhookDeliveries.AddRange(deliveries);
        message.MarkWebhooksFannedOut(now);

        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return deliveries.Count;
        }
        catch (DbUpdateException ex) when (IsDuplicate(ex))
        {
            // The unique index on (PartnerId, OutboxMessageId) rejected a second copy, which is
            // the fan-out being idempotent rather than a fault. Expected after a crash between
            // the inserts and the watermark update.
            FanOutAlreadyDone(logger, message.Id);

            foreach (var entry in context.ChangeTracker.Entries<WebhookDelivery>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            return 0;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<WebhookDelivery>> ListDueAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken) =>
        await context.WebhookDeliveries
            .IgnoreQueryFilters()
            .Where(d => d.Status == WebhookDeliveryStatus.Pending && d.NextAttemptAt <= now)
            .OrderBy(d => d.NextAttemptAt)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task SaveAttemptAsync(WebhookDelivery delivery, CancellationToken cancellationToken) =>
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
        var query = context.WebhookDeliveries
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
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool IsDuplicate(DbUpdateException exception) =>
        exception.InnerException is Microsoft.Data.SqlClient.SqlException
        {
            Number: 2601 or 2627,
        };

    [LoggerMessage(
        EventId = 6300,
        Level = LogLevel.Debug,
        Message = "Event {OutboxMessageId} was already fanned out; the duplicate was rejected.")]
    private static partial void FanOutAlreadyDone(ILogger logger, Guid outboxMessageId);
}
