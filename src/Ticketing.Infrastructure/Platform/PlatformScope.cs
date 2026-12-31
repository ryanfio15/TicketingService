using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Abstractions;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Platform;

/// <summary>
/// The only place in this system where the tenant query filter is bypassed.
/// </summary>
/// <remarks>
/// <para>
/// The tenant filter is bypassed here deliberately, and this is the only place it is bypassed on
/// behalf of <em>a request</em>. Other repositories in this project do it too, for work that has
/// no request and therefore no tenant: the outbox dispatcher, the reconciler, the cross-shard
/// order tasks. The difference that matters is reachability — those serve the worker, while this
/// one answers an HTTP endpoint, so it sits behind a policy that no organization can grant and
/// puts the organization back into every predicate.
/// </para>
/// <para>
/// Reads only. There is deliberately no write path here: a platform operator changing a tenant's
/// data would be doing it without that tenant's audit trail, and provisioning — the one platform
/// write that is wanted — belongs to the privileged command of
/// <see href="../../../docs/design/adr/0030-organizations-are-provisioned-by-the-platform-and-their-people-come-from-their-own-provider.md">ADR 0030</see>,
/// not to an HTTP surface.
/// </para>
/// </remarks>
/// <param name="scopes">One entry per database, so products and slots can be read from all of them.</param>
public sealed class PlatformScope(ShardScopes scopes) : IPlatformScope
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<PlatformOrganization>> ListOrganizationsAsync(
        CancellationToken cancellationToken)
    {
        await using var control = Control().CreateAsyncScope();
        var context = control.ServiceProvider.GetRequiredService<TicketingDbContext>();

        var organizations = await context.Organizations
            .IgnoreQueryFilters()
            .AsNoTracking()
            .OrderBy(o => o.Id)
            .Select(o => new { o.Id, o.Name, Status = o.Status.ToString() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var venues = await context.Venues
            .IgnoreQueryFilters()
            .AsNoTracking()
            .GroupBy(v => v.OrganizationId)
            .Select(group => new { OrganizationId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.OrganizationId, row => row.Count, cancellationToken)
            .ConfigureAwait(false);

        // Counted across every database, because an event that moved shard still belongs to the
        // organization that owns it (ADR 0017). Counting only the control database would show a
        // busy organization as empty.
        var products = new Dictionary<Guid, int>();

        foreach (var shard in scopes.All)
        {
            await using var each = shard.CreateAsyncScope();
            var shardContext = each.ServiceProvider.GetRequiredService<TicketingDbContext>();

            var counts = await shardContext.Products
                .IgnoreQueryFilters()
                .AsNoTracking()
                .GroupBy(p => p.OrganizationId)
                .Select(group => new { OrganizationId = group.Key, Count = group.Count() })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in counts)
            {
                products[row.OrganizationId] = products.GetValueOrDefault(row.OrganizationId) + row.Count;
            }
        }

        return
        [
            .. organizations.Select(o => new PlatformOrganization(
                o.Id,
                o.Name,
                o.Status,
                venues.GetValueOrDefault(o.Id),
                products.GetValueOrDefault(o.Id))),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PlatformVenue>> ListVenuesAsync(
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var control = Control().CreateAsyncScope();
        var context = control.ServiceProvider.GetRequiredService<TicketingDbContext>();

        return await context.Venues
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(v => v.OrganizationId == organizationId)
            .OrderBy(v => v.Id)
            .Select(v => new PlatformVenue(v.Id, v.Name, v.TimeZoneId, v.MaxCapacity))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PlatformProduct>> ListProductsAsync(
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        var found = new List<PlatformProduct>();

        foreach (var shard in scopes.All)
        {
            await using var each = shard.CreateAsyncScope();
            var context = each.ServiceProvider.GetRequiredService<TicketingDbContext>();

            // The shard's name travels with each row, because "which database is this event on?"
            // is the question a platform operator opens this screen to answer.
            var products = await context.Products
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(p => p.OrganizationId == organizationId)
                .OrderBy(p => p.Id)
                .Select(p => new
                {
                    p.Id,
                    p.VenueId,
                    p.Name,
                    Kind = p.Kind.ToString(),
                    Status = p.Status.ToString(),
                    SlotCount = context.Slots.IgnoreQueryFilters().Count(s => s.ProductId == p.Id),
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            found.AddRange(products.Select(p => new PlatformProduct(
                p.Id, p.VenueId, p.Name, p.Kind, p.Status, shard.Name, p.SlotCount)));
        }

        return found;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PlatformSlot>> ListSlotsAsync(
        Guid organizationId,
        Guid productId,
        CancellationToken cancellationToken)
    {
        foreach (var shard in scopes.All)
        {
            await using var each = shard.CreateAsyncScope();
            var context = each.ServiceProvider.GetRequiredService<TicketingDbContext>();

            // The organization is part of the predicate rather than checked afterwards, so a
            // platform caller cannot read a product by guessing its id under the wrong
            // organization and have the screen show it anyway.
            var slots = await context.Slots
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(s => s.OrganizationId == organizationId && s.ProductId == productId)
                .OrderBy(s => s.StartsAt)
                // Summed over every pool of the slot, not taken from one of them. A slot has a
                // shared pool and optionally an allotment pool per channel, and an allotment's
                // units are carved out of the shared pool rather than added to it, so the slot's
                // real capacity is the total. Reading one pool would report a slot with an
                // allotment as smaller than it is -- and, with no ordering to say which pool came
                // first, might report the allotment's numbers as the whole slot's.
                .Select(s => new PlatformSlot(
                    s.Id,
                    s.StartsAt,
                    s.EndsAt,
                    s.Status.ToString(),
                    context.InventoryPools
                        .IgnoreQueryFilters()
                        .Where(p => p.SlotId == s.Id)
                        .Sum(p => (int?)p.Capacity) ?? 0,
                    context.InventoryPools
                        .IgnoreQueryFilters()
                        .Where(p => p.SlotId == s.Id)
                        .Sum(p => (int?)p.Held) ?? 0,
                    context.InventoryPools
                        .IgnoreQueryFilters()
                        .Where(p => p.SlotId == s.Id)
                        .Sum(p => (int?)p.Sold) ?? 0))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            // The first database that has the product owns it: a slice lives on exactly one at a
            // time (ADR 0023), and an old copy left behind by a move is deleted later.
            if (slots.Count > 0)
            {
                return slots;
            }
        }

        return [];
    }

    private ShardScope Control() =>
        scopes.All.FirstOrDefault(shard => shard.IsControl)
        ?? throw new InvalidOperationException("No control database is configured.");
}
