using Microsoft.Extensions.Logging;
using Ticketing.Application.Abstractions;
using Ticketing.Contracts;

namespace Ticketing.Application.Platform;

/// <summary>
/// What the people who run this deployment may see: every organization on it, and what each one
/// has configured (ADR 0031).
/// </summary>
/// <remarks>
/// <para>
/// This is the platform plane, not an organization's own administration. The difference is not
/// cosmetic: every other use case in this system is scoped to the caller's <c>org_id</c> claim and
/// cannot see past it, which is invariant 7. These methods deliberately see past it, which is why
/// they read through <see cref="IPlatformScope"/>, why the policy behind them is not an
/// organization role, and why each read is logged with the actor who made it.
/// </para>
/// <para>
/// Reads are logged rather than written to the audit trail. Invariant 9 names the actions that
/// require an <c>AuditEntry</c> — refund, void, capacity change, role change — and all of them
/// change something; making a list screen write a row per page view would put a database write on
/// a read path for a weaker record than the log already keeps. Acting <em>as</em> an organization,
/// if that is ever built, is a different matter and must be audited (ADR 0030 decision 4).
/// </para>
/// </remarks>
/// <param name="platform">The sanctioned cross-tenant reader.</param>
/// <param name="actor">Who is asking, for the log.</param>
/// <param name="logger">Log sink.</param>
public sealed partial class PlatformService(
    IPlatformScope platform,
    ICurrentActor actor,
    ILogger<PlatformService> logger)
{
    /// <summary>Lists every organization on this deployment.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The organizations, with how many venues and products each has.</returns>
    public async Task<IReadOnlyList<PlatformOrganizationResponse>> ListOrganizationsAsync(
        CancellationToken cancellationToken)
    {
        var organizations = await platform
            .ListOrganizationsAsync(cancellationToken)
            .ConfigureAwait(false);

        OrganizationsRead(logger, actor.ActorId, organizations.Count);

        return
        [
            .. organizations.Select(o => new PlatformOrganizationResponse(
                o.Id, o.Name, o.Status, o.VenueCount, o.ProductCount)),
        ];
    }

    /// <summary>Lists one organization's venues.</summary>
    /// <param name="organizationId">The organization to read.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its venues.</returns>
    public async Task<IReadOnlyList<PlatformVenueResponse>> ListVenuesAsync(
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        var venues = await platform
            .ListVenuesAsync(organizationId, cancellationToken)
            .ConfigureAwait(false);

        TenantRead(logger, actor.ActorId, organizationId, "venues", venues.Count);

        return [.. venues.Select(v => new PlatformVenueResponse(v.Id, v.Name, v.TimeZoneId, v.MaxCapacity))];
    }

    /// <summary>Lists one organization's events, across every database.</summary>
    /// <param name="organizationId">The organization to read.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its products, each saying which database holds it.</returns>
    public async Task<IReadOnlyList<PlatformProductResponse>> ListProductsAsync(
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        var products = await platform
            .ListProductsAsync(organizationId, cancellationToken)
            .ConfigureAwait(false);

        TenantRead(logger, actor.ActorId, organizationId, "products", products.Count);

        return
        [
            .. products.Select(p => new PlatformProductResponse(
                p.Id, p.VenueId, p.Name, p.Kind, p.Status, p.Shard, p.SlotCount)),
        ];
    }

    /// <summary>Lists one event's occurrences.</summary>
    /// <param name="organizationId">The organization that owns the product.</param>
    /// <param name="productId">The product to read.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its slots, soonest first, with their capacity and what is held and sold.</returns>
    public async Task<IReadOnlyList<PlatformSlotResponse>> ListSlotsAsync(
        Guid organizationId,
        Guid productId,
        CancellationToken cancellationToken)
    {
        var slots = await platform
            .ListSlotsAsync(organizationId, productId, cancellationToken)
            .ConfigureAwait(false);

        TenantRead(logger, actor.ActorId, organizationId, "slots", slots.Count);

        return
        [
            .. slots.Select(s => new PlatformSlotResponse(
                s.Id, s.StartsAt, s.EndsAt, s.Status, s.Capacity, s.Held, s.Sold)),
        ];
    }

    [LoggerMessage(
        EventId = 4000,
        Level = LogLevel.Information,
        Message = "Platform caller {ActorId} listed {Count} organizations.")]
    private static partial void OrganizationsRead(ILogger logger, string actorId, int count);

    // Names the organization, because "who looked at this customer's data, and when" is the
    // question this log exists to answer.
    [LoggerMessage(
        EventId = 4001,
        Level = LogLevel.Information,
        Message = "Platform caller {ActorId} read {Count} {What} of organization {OrganizationId}.")]
    private static partial void TenantRead(
        ILogger logger, string actorId, Guid organizationId, string what, int count);
}
