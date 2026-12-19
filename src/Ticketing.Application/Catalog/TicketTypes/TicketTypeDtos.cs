using Ticketing.Application.Common;

namespace Ticketing.Application.Catalog.TicketTypes;

/// <summary>Request to add a ticket type to a product.</summary>
/// <param name="Code">
/// Stable machine code, unique within the product, e.g. <c>ADULT</c>. Uppercased on the way in.
/// </param>
/// <param name="Name">Display name. Required, at most 100 characters.</param>
/// <param name="BasePrice">
/// Base price, or null to add the category now and price it later. A product cannot be
/// published while any of its ticket types is unpriced.
/// </param>
/// <param name="MinPerOrder">Smallest per-order quantity. At least 1.</param>
/// <param name="MaxPerOrder">Largest per-order quantity. At most 100.</param>
public sealed record CreateTicketTypeRequest(
    string? Code,
    string? Name,
    MoneyDto? BasePrice,
    int MinPerOrder,
    int MaxPerOrder);

/// <summary>Request to update a ticket type.</summary>
/// <param name="Name">New display name.</param>
/// <param name="BasePrice">New base price, or null to clear it.</param>
/// <param name="MinPerOrder">New smallest per-order quantity.</param>
/// <param name="MaxPerOrder">New largest per-order quantity.</param>
/// <remarks>
/// The code is not updatable: partners and stored order lines reference it. Changing a price
/// never alters what an existing order was charged, because prices are frozen on the order line
/// at checkout.
/// </remarks>
public sealed record UpdateTicketTypeRequest(
    string? Name,
    MoneyDto? BasePrice,
    int MinPerOrder,
    int MaxPerOrder);

/// <summary>A ticket type as returned by the API.</summary>
/// <param name="Id">Identity.</param>
/// <param name="ProductId">Owning product.</param>
/// <param name="Code">Stable machine code.</param>
/// <param name="Name">Display name.</param>
/// <param name="BasePrice">Base price, or null when it has not been set yet.</param>
/// <param name="MinPerOrder">Smallest per-order quantity.</param>
/// <param name="MaxPerOrder">Largest per-order quantity.</param>
/// <param name="IsActive">Whether this ticket type may currently be sold.</param>
/// <param name="ETag">Concurrency token. Send it back in <c>If-Match</c> on updates.</param>
public sealed record TicketTypeResponse(
    Guid Id,
    Guid ProductId,
    string Code,
    string Name,
    MoneyDto? BasePrice,
    int MinPerOrder,
    int MaxPerOrder,
    bool IsActive,
    string ETag);
