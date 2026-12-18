namespace Ticketing.Application.Catalog.Venues;

/// <summary>Request to create a venue.</summary>
/// <param name="Name">Display name. Required, at most 200 characters, unique in the organization.</param>
/// <param name="TimeZoneId">IANA time zone identifier, e.g. <c>America/New_York</c>.</param>
/// <param name="MaxCapacity">Building limit. Must be greater than zero.</param>
public sealed record CreateVenueRequest(string? Name, string? TimeZoneId, int MaxCapacity);

/// <summary>Request to update a venue.</summary>
/// <param name="Name">New display name.</param>
/// <param name="MaxCapacity">New building limit.</param>
/// <remarks>
/// The time zone is not updatable. Changing it would silently move every existing slot's sales
/// window and reporting day boundary, so it is a new venue rather than an edit.
/// </remarks>
public sealed record UpdateVenueRequest(string? Name, int MaxCapacity);

/// <summary>A venue as returned by the API.</summary>
/// <param name="Id">Identity.</param>
/// <param name="Name">Display name.</param>
/// <param name="TimeZoneId">IANA time zone identifier.</param>
/// <param name="MaxCapacity">Building limit.</param>
/// <param name="ETag">
/// Opaque concurrency token from the row version. Send it back in <c>If-Match</c> on updates.
/// </param>
public sealed record VenueResponse(
    Guid Id,
    string Name,
    string TimeZoneId,
    int MaxCapacity,
    string ETag);
