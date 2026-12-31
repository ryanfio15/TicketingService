namespace Ticketing.Application.Abstractions;

/// <summary>
/// Reads that legitimately cross organizations, for the platform plane and nothing else.
/// </summary>
/// <remarks>
/// <para>
/// This is the escape hatch [ADR 0002](../../../docs/design/adr/0002-organization-provisioning.md)
/// decision 3 asked for and deferred until there was a real cross-tenant reader to design it
/// against. The platform plane is that reader
/// ([ADR 0030](../../../docs/design/adr/0030-organizations-are-provisioned-by-the-platform-and-their-people-come-from-their-own-provider.md)
/// decision 4), so it exists now.
/// </para>
/// <para>
/// It is, by construction, a way to defeat the tenancy invariant, so it is deliberately tiny and
/// deliberately named.
/// </para>
/// <para>
/// It is <em>not</em>, however, the only place this system bypasses the tenant filter, and saying
/// so would be false: about twenty <c>IgnoreQueryFilters</c> calls already sit in the repositories
/// that serve work with no request behind it — the outbox dispatcher, the reconciler, cross-shard
/// order tasks. ADR 0002 decision 3 hoped to gather those here; they were written before this
/// existed and gathering them is its own change. What this interface does guarantee is narrower
/// and still worth having: a cross-tenant read reachable from <em>a request</em> goes through
/// here, behind a policy no tenant can be granted, and <c>PlatformEndpointTests</c> fails the
/// build if the API layer ever bypasses a filter itself.
/// </para>
/// <para>
/// Nothing a controller can reach may depend on this. The only consumer is a use case behind the
/// platform-admin policy, which is not an organization role and cannot be granted to a tenant's
/// staff.
/// </para>
/// </remarks>
public interface IPlatformScope
{
    /// <summary>Every organization on this deployment, oldest first.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The organizations, with no tenant filter applied.</returns>
    Task<IReadOnlyList<PlatformOrganization>> ListOrganizationsAsync(CancellationToken cancellationToken);

    /// <summary>One organization's venues.</summary>
    /// <param name="organizationId">The organization to read.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its venues, oldest first.</returns>
    Task<IReadOnlyList<PlatformVenue>> ListVenuesAsync(
        Guid organizationId,
        CancellationToken cancellationToken);

    /// <summary>One organization's products, across every database.</summary>
    /// <param name="organizationId">The organization to read.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its products, oldest first.</returns>
    /// <remarks>
    /// Products live on the shard that owns their slice (ADR 0017), so this reads every database
    /// rather than one. A platform view that read only the control database would show an
    /// organization as empty the moment its events were moved.
    /// </remarks>
    Task<IReadOnlyList<PlatformProduct>> ListProductsAsync(
        Guid organizationId,
        CancellationToken cancellationToken);

    /// <summary>One product's slots.</summary>
    /// <param name="organizationId">The organization that owns the product.</param>
    /// <param name="productId">The product to read.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its slots, soonest first.</returns>
    Task<IReadOnlyList<PlatformSlot>> ListSlotsAsync(
        Guid organizationId,
        Guid productId,
        CancellationToken cancellationToken);
}

/// <summary>An organization as the platform plane sees it.</summary>
/// <param name="Id">Identity, and the value a member's <c>org_id</c> claim must carry.</param>
/// <param name="Name">Display name.</param>
/// <param name="Status">Active or Suspended.</param>
/// <param name="VenueCount">How many venues it has.</param>
/// <param name="ProductCount">How many products it has, across every database.</param>
public sealed record PlatformOrganization(
    Guid Id,
    string Name,
    string Status,
    int VenueCount,
    int ProductCount);

/// <summary>A venue as the platform plane sees it.</summary>
/// <param name="Id">Identity.</param>
/// <param name="Name">Display name.</param>
/// <param name="TimeZoneId">IANA time zone its sales windows are expressed in.</param>
/// <param name="MaxCapacity">Largest capacity a slot here may have.</param>
public sealed record PlatformVenue(Guid Id, string Name, string TimeZoneId, int MaxCapacity);

/// <summary>A product as the platform plane sees it.</summary>
/// <param name="Id">Identity.</param>
/// <param name="VenueId">The venue it runs at.</param>
/// <param name="Name">Display name.</param>
/// <param name="Kind">Event, TimedAdmission, Class or Reservation.</param>
/// <param name="Status">Draft, Published or Archived.</param>
/// <param name="Shard">Which database holds it.</param>
/// <param name="SlotCount">How many occurrences it has.</param>
public sealed record PlatformProduct(
    Guid Id,
    Guid VenueId,
    string Name,
    string Kind,
    string Status,
    string Shard,
    int SlotCount);

/// <summary>A slot as the platform plane sees it.</summary>
/// <param name="Id">Identity.</param>
/// <param name="StartsAt">When it starts, in UTC.</param>
/// <param name="EndsAt">When it ends, in UTC.</param>
/// <param name="Status">Scheduled or Cancelled.</param>
/// <param name="Capacity">Units the slot holds, summed over its shared pool and any allotments.</param>
/// <param name="Held">Units held by baskets, summed the same way.</param>
/// <param name="Sold">Units sold, summed the same way.</param>
public sealed record PlatformSlot(
    Guid Id,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string Status,
    int Capacity,
    int Held,
    int Sold);
