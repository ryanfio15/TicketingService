using Microsoft.EntityFrameworkCore.ChangeTracking;
using Ticketing.Domain.Admin;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Common;
using Ticketing.Domain.Idempotency;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Organizations;
using Ticketing.Domain.Partners;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Pricing;
using Ticketing.Domain.Reconciliation;
using Ticketing.Domain.Reporting;
using Ticketing.Domain.Sharding;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Venues;
using Ticketing.Domain.Webhooks;
using Ticketing.Infrastructure.Reporting;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Which slice each table's rows belong to, and so what moves with an event.</summary>
/// <remarks>
/// Rows owned by another entity, such as order lines, belong to their owner's slice. That matters for an
/// order for events on two shards: the line's own id names the event's slice, but the line is kept with
/// the order.
/// </remarks>
internal static class SliceMap
{
    /// <summary>The column that names the slice when the row's id does not.</summary>
    public const string Column = "SliceId";

    /// <summary>Entities whose id names their slice.</summary>
    public static readonly IReadOnlySet<Type> ById = new HashSet<Type>
    {
        typeof(Product),
        typeof(Slot),
        typeof(TicketType),
        typeof(PriceRule),
        typeof(InventoryPool),
        typeof(Hold),
        typeof(PromoCodeRedemption),
        typeof(Cart),
        typeof(Order),
        typeof(Payment),
        typeof(Refund),
        typeof(Exchange),
        typeof(Ticket),
        typeof(SlotCancellation),
        typeof(ShardTask),
    };

    /// <summary>Entities with a <see cref="Column"/>.</summary>
    public static readonly IReadOnlySet<Type> ByColumn = new HashSet<Type>
    {
        typeof(AuditEntry),
        typeof(OutboxMessage),
        typeof(InboxMessage),
        typeof(IdempotencyRecord),
        typeof(ShardTaskReceipt),
        typeof(Redemption),
        typeof(WebhookDelivery),
    };

    /// <summary>Entities that belong to no event: copied to every shard, or about a whole shard.</summary>
    public static readonly IReadOnlySet<Type> Shared = new HashSet<Type>
    {
        typeof(Organization),
        typeof(OrganizationSigningKey),
        typeof(Venue),
        typeof(Channel),
        typeof(Partner),
        typeof(AppUser),
        typeof(SalesRollup),
        typeof(ReconciliationFinding),
        typeof(SliceAssignment),
        typeof(SliceOwnership),
        typeof(SliceMove),
        typeof(ShardEntry),
        typeof(ReportingCopy),
    };

    /// <summary>Finds the slice of a row whose id, or whose owner's id, names it.</summary>
    /// <param name="entry">The tracked row.</param>
    /// <returns>The slice, or <see langword="null"/> when the id does not say.</returns>
    public static int? FindById(EntityEntry entry)
    {
        if (entry.Entity is Entity entity)
        {
            if (ById.Contains(entity.GetType()))
            {
                return RoutedId.SliceOf(entity.Id);
            }
        }

        // Owned by an owned entity does not occur in this model.
        return entry.Metadata.FindOwnership() is { } owner
            && ById.Contains(owner.PrincipalEntityType.ClrType)
            && entry.Property(owner.Properties[0].Name).CurrentValue is Guid ownerId
                ? RoutedId.SliceOf(ownerId)
                : null;
    }
}
