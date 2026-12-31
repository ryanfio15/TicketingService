using Ticketing.Domain.Catalog;

namespace Ticketing.Contracts;

/// <summary>Request to create a product. It starts in <c>Draft</c>.</summary>
/// <param name="VenueId">Venue whose slots this product runs in.</param>
/// <param name="Name">Display name. Required, at most 200 characters.</param>
/// <param name="Kind">Event, TimedAdmission, Class or Reservation.</param>
/// <param name="Description">Optional description, at most 2000 characters.</param>
/// <param name="DefaultSlotCapacity">Capacity each new slot gets. Must be greater than zero.</param>
/// <param name="HoldMinutes">
/// How long a hold on this product lasts, 1 to 60 minutes. Omit for the 10-minute default.
/// </param>
public sealed record CreateProductRequest(
    Guid VenueId,
    string? Name,
    ProductKind Kind,
    string? Description,
    int DefaultSlotCapacity,
    int? HoldMinutes = null);

/// <summary>Request to update a product's descriptive fields.</summary>
/// <param name="Name">New display name.</param>
/// <param name="Description">New description, or null to clear it.</param>
/// <param name="DefaultSlotCapacity">New default capacity for slots created from now on.</param>
/// <param name="HoldMinutes">
/// New hold duration, 1 to 60 minutes. Omit to leave it as it is. Holds already placed keep the
/// duration they were given.
/// </param>
/// <remarks>
/// Venue and kind are not updatable: both change what the product fundamentally is, and slots
/// and inventory already reference them.
/// </remarks>
public sealed record UpdateProductRequest(
    string? Name,
    string? Description,
    int DefaultSlotCapacity,
    int? HoldMinutes = null);

/// <summary>Optional details for publishing a product.</summary>
/// <param name="ExpectedOrdersPerSecond">
/// How many orders per second you expect when sales open, 1 to 100000. The system makes room for them ahead of
/// time. Omit it to have it estimated from the stock. It limits nothing.
/// </param>
public sealed record PublishProductRequest(int? ExpectedOrdersPerSecond = null);

/// <summary>A product as returned by the API.</summary>
/// <param name="Id">Identity.</param>
/// <param name="VenueId">Owning venue.</param>
/// <param name="Name">Display name.</param>
/// <param name="Kind">What kind of product this is.</param>
/// <param name="Description">Description, if any.</param>
/// <param name="DefaultSlotCapacity">Default capacity per slot.</param>
/// <param name="HoldMinutes">How long a hold on this product lasts, in minutes.</param>
/// <param name="Status">Draft, Published or Archived.</param>
/// <param name="ETag">Concurrency token. Send it back in <c>If-Match</c> on updates.</param>
/// <param name="ExpectedOrdersPerSecond">
/// Orders per second expected when sales open, or null when it is estimated from the stock.
/// </param>
public sealed record ProductResponse(
    Guid Id,
    Guid VenueId,
    string Name,
    ProductKind Kind,
    string? Description,
    int DefaultSlotCapacity,
    int HoldMinutes,
    ProductStatus Status,
    string ETag,
    int? ExpectedOrdersPerSecond = null);
