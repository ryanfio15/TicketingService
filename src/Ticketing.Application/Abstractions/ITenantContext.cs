namespace Ticketing.Application.Abstractions;

/// <summary>
/// The organization the current request acts on behalf of, taken from the token's
/// <c>org_id</c> claim. Never from a request body or route value.
/// </summary>
/// <remarks>
/// Implemented in the API layer from the authenticated principal, and in the worker from the
/// job's own context. Data scoping is enforced in the data layer, not only in controllers
/// (docs/design/phase1.md section 5).
/// </remarks>
public interface ITenantContext
{
    /// <summary>
    /// The current organization, or <see cref="Guid.Empty"/> when there is no authenticated
    /// tenant. An empty value must match no rows rather than every row.
    /// </summary>
    Guid OrganizationId { get; }

    /// <summary>
    /// The channel a partner or sales client is confined to, or null for staff callers who
    /// are not channel-scoped. Taken from the <c>channel_id</c> claim.
    /// </summary>
    Guid? ChannelId { get; }

    /// <summary>
    /// The venue a gate device is stationed at, or null for callers that are not gates. Taken
    /// from the <c>venue_id</c> claim.
    /// </summary>
    /// <remarks>
    /// Redemption's <c>WrongVenue</c> guard binds from this and never from the request body
    /// (spec section 10). A scanner that could assert its own venue could admit a ticket for any
    /// venue in the organization, which is the whole thing the guard exists to stop.
    /// </remarks>
    Guid? VenueId { get; }
}
