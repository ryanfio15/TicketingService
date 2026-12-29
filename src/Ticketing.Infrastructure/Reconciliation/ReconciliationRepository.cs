using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Reconciliation;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Reconciliation;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Reconciliation;

/// <summary>
/// EF Core implementation of <see cref="IReconciliationRepository"/>.
/// </summary>
/// <remarks>
/// Every query is deliberately cross-tenant and says so: the daily job runs for every
/// organization at once and carries the tenant on each row it returns, so nothing downstream has
/// to infer it (ADR 0007).
/// </remarks>
/// <param name="context">The write-side context.</param>
/// <param name="shards">Asks every shard, for what the provider reports as one total.</param>
/// <param name="timeProvider">The clock, for the drift check's cutoff.</param>
internal sealed class ReconciliationRepository(
    TicketingDbContext context,
    ShardFanOut shards,
    TimeProvider timeProvider) : IReconciliationRepository
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<RecordedSettlement>> ListRecordedSettlementsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var recorded = await shards
            .QueryAsync(
                async (shard, token) =>
                {
                    var payments = await shard.Payments
                        .AsNoTracking()
                        .IgnoreQueryFilters()
                        // Windowed on when the money settled, not when the intent was created: the provider's
                        // ledger is a record of movement, and an intent created yesterday that settled today
                        // belongs in today's comparison on both sides.
                        //
                        // A refunded payment was still taken, and the provider still lists it.
                        .Where(p => (p.Status == PaymentStatus.Succeeded
                                || p.Status == PaymentStatus.PartiallyRefunded
                                || p.Status == PaymentStatus.Refunded)
                            && p.SettledAt >= from
                            && p.SettledAt < to)
                        .Select(p => new RecordedSettlement(
                            p.OrganizationId,
                            p.ProviderRef,
                            p.Amount,
                            p.Currency,
                            false,
                            p.SettledAt!.Value))
                        .ToListAsync(token)
                        .ConfigureAwait(false);

                    // Refunds are matched on the payment's reference rather than their own. The provider's
                    // ledger reports a refund against the charge it reverses, and that charge reference is
                    // the only identifier both sides agree on.
                    //
                    // Read per payment rather than per refund: a refund can be split over two, and one that
                    // failed half-way still returned its first part.
                    var refunds = await shard.Refunds
                        .AsNoTracking()
                        .IgnoreQueryFilters()
                        .SelectMany(r => r.Payments, (refund, part) => new { refund, part })
                        .Where(x => x.part.SettledAt >= from && x.part.SettledAt < to)
                        .Join(
                            shard.Payments.AsNoTracking().IgnoreQueryFilters(),
                            x => x.part.PaymentId,
                            payment => payment.Id,
                            (x, payment) => new RecordedSettlement(
                                x.refund.OrganizationId,
                                payment.ProviderRef,
                                x.part.Amount,
                                x.refund.Currency,
                                true,
                                x.part.SettledAt!.Value))
                        .ToListAsync(token)
                        .ConfigureAwait(false);

                    return (IReadOnlyList<RecordedSettlement>)[.. payments, .. refunds];
                },
                cancellationToken)
            .ConfigureAwait(false);

        return [.. recorded.SelectMany(settlements => settlements)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InventoryDrift>> ListInventoryDriftAsync(
        CancellationToken cancellationToken)
    {
        // Only slots that have already started. A pool for a slot still selling changes between
        // the counter read and the ticket count, and reporting that as drift would cry wolf on
        // every popular on-sale, which is exactly when nobody can afford a false alarm.
        var cutoff = timeProvider.GetUtcNow();

        // An order in another database left its lines here on the receipt of the sale.
        var soldFromElsewhere = context.Database.SqlQuery<SoldElsewhere>($"""
            SELECT r.OrderId, line.Id AS LineId, line.HoldId
            FROM   ShardTaskReceipts r
                   CROSS APPLY OPENJSON(r.Payload)
                   WITH (Id uniqueidentifier '$.Id', HoldId uniqueidentifier '$.HoldId') line
            WHERE  r.Kind = 'Sell'
              AND  r.Outcome = 'Done'
              AND  NOT EXISTS (SELECT 1 FROM Orders o WHERE o.Id = r.OrderId)
            """);

        var rows = await context.InventoryPools
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Join(
                context.Slots.AsNoTracking().IgnoreQueryFilters()
                    .Where(s => s.StartsAt <= cutoff),
                pool => pool.SlotId,
                slot => slot.Id,
                (pool, slot) => new
                {
                    pool.OrganizationId,
                    PoolId = pool.Id,
                    pool.SlotId,
                    pool.ChannelId,
                    pool.Sold,

                    // Only the tickets sold from this pool, found through the hold on their order
                    // line: a slot with allotments has several pools.
                    // Not Exchanged: an exchange puts the units it takes back on sale.
                    LiveTickets = (
                        from ticket in context.Tickets.IgnoreQueryFilters()
                        from order in context.Orders.IgnoreQueryFilters()
                            .Where(o => o.Id == ticket.OrderId)
                        from line in order.Lines.Where(l => l.Id == ticket.OrderLineId)
                        join hold in context.Holds.IgnoreQueryFilters() on line.HoldId equals hold.Id
                        where ticket.SlotId == pool.SlotId
                            && hold.PoolId == pool.Id
                            && (ticket.Status == TicketStatus.Issued
                                || ticket.Status == TicketStatus.Redeemed)
                        select ticket.Id).Count()
                        + (
                        from ticket in context.Tickets.IgnoreQueryFilters()
                        join line in soldFromElsewhere
                            on new { ticket.OrderId, LineId = ticket.OrderLineId }
                            equals new { line.OrderId, line.LineId }
                        join hold in context.Holds.IgnoreQueryFilters() on line.HoldId equals hold.Id
                        where ticket.SlotId == pool.SlotId
                            && hold.PoolId == pool.Id
                            && (ticket.Status == TicketStatus.Issued
                                || ticket.Status == TicketStatus.Redeemed)
                        select ticket.Id).Count(),
                })
            .Where(row => row.Sold != row.LiveTickets)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .Select(row => new InventoryDrift(
                row.OrganizationId,
                row.PoolId,
                row.SlotId,
                row.ChannelId,
                row.Sold,
                row.LiveTickets))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<Guid?> FindOrganizationForPaymentAsync(
        string providerRef,
        CancellationToken cancellationToken)
    {
        var owners = await shards
            .QueryAsync(
                (shard, token) => shard.Payments
                    .AsNoTracking()
                    .IgnoreQueryFilters()
                    .Where(p => p.ProviderRef == providerRef)
                    .Select(p => (Guid?)p.OrganizationId)
                    .FirstOrDefaultAsync(token),
                cancellationToken)
            .ConfigureAwait(false);

        return owners.FirstOrDefault(owner => owner is not null);
    }

    /// <inheritdoc />
    public async Task<bool> UpsertAsync(
        ReconciliationFinding finding,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(finding);

        var existing = await context.ReconciliationFindings
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                f => f.OrganizationId == finding.OrganizationId
                    && f.Fingerprint == finding.Fingerprint,
                cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            existing.Redetect(finding.LastDetectedAt, finding.Detail);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return false;
        }

        context.ReconciliationFindings.Add(finding);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <inheritdoc />
    public async Task<int> ResolveMissingAsync(
        ReconciliationFindingKind kind,
        IReadOnlyCollection<string> stillOpenFingerprints,
        DateTimeOffset resolvedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stillOpenFingerprints);

        var fingerprints = stillOpenFingerprints.ToArray();

        var stale = await context.ReconciliationFindings
            .IgnoreQueryFilters()
            .Where(f => f.Kind == kind
                && f.ResolvedAt == null
                && !fingerprints.Contains(f.Fingerprint))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var finding in stale)
        {
            // Closed by the pass rather than by a person, so ResolvedBy stays null: nobody
            // decided this was acceptable, the discrepancy simply stopped being there.
            finding.Resolve(resolvedBy: null, resolvedAt);
        }

        if (stale.Count > 0)
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return stale.Count;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReconciliationFinding>> ListAsync(
        Guid organizationId,
        bool openOnly,
        int limit,
        CancellationToken cancellationToken)
    {
        var pages = await shards
            .QueryAsync(
                async (shard, token) =>
                {
                    var query = shard.ReconciliationFindings
                        .AsNoTracking()
                        .IgnoreQueryFilters()
                        .Where(f => f.OrganizationId == organizationId);

                    if (openOnly)
                    {
                        query = query.Where(f => f.ResolvedAt == null);
                    }

                    return await query
                        .OrderByDescending(f => f.LastDetectedAt)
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
            .OrderByDescending(finding => finding.LastDetectedAt)
            .Take(limit)];
    }

    /// <inheritdoc />
    public Task<ReconciliationFinding?> GetAsync(
        Guid organizationId,
        Guid id,
        CancellationToken cancellationToken) =>
        context.ReconciliationFindings
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                f => f.OrganizationId == organizationId && f.Id == id,
                cancellationToken);

    /// <summary>One line of an order in another database, sold here.</summary>
    private sealed record SoldElsewhere(Guid OrderId, Guid LineId, Guid HoldId);
}
