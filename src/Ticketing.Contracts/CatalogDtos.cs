using Ticketing.Domain.Catalog;

namespace Ticketing.Contracts;

/// <summary>
/// What a shopper may be told about a product (ADR 0029).
/// </summary>
/// <param name="Id">Identity, used to ask for its slots.</param>
/// <param name="Name">Display name.</param>
/// <param name="Kind">Event, TimedAdmission, Class or Reservation.</param>
/// <param name="Description">Description, if any.</param>
/// <param name="VenueId">The venue it runs at.</param>
/// <param name="VenueName">That venue's name, so a storefront need not ask twice.</param>
/// <param name="VenueTimeZoneId">
/// The venue's IANA time zone. A slot's times are UTC on the wire; this is what they mean locally,
/// and showing "19:30" without it is how a buyer arrives on the wrong evening.
/// </param>
/// <remarks>
/// Deliberately not <see cref="ProductResponse"/>. That record carries the concurrency token and
/// the expected order rate, which are an administrator's business: a shopper-facing endpoint
/// should not hand out the figures this organization uses to size its own database, and a record
/// shared between the two surfaces would grow a field one day that nobody meant to publish.
/// </remarks>
public sealed record CatalogProductResponse(
    Guid Id,
    string Name,
    ProductKind Kind,
    string? Description,
    Guid VenueId,
    string VenueName,
    string VenueTimeZoneId);

/// <summary>One occurrence a shopper may buy into.</summary>
/// <param name="Id">Identity, used to ask for availability and to place a hold.</param>
/// <param name="StartsAt">When it starts, in UTC.</param>
/// <param name="EndsAt">When it ends, in UTC.</param>
/// <param name="SalesOpenAt">When it goes on sale, in UTC, or null if it already is.</param>
/// <param name="SalesCloseAt">When it comes off sale, in UTC.</param>
/// <param name="IsOnSaleNow">
/// Whether it may be bought at this instant, worked out by the server rather than left to each
/// client's clock.
/// </param>
public sealed record CatalogSlotResponse(
    Guid Id,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    DateTimeOffset? SalesOpenAt,
    DateTimeOffset SalesCloseAt,
    bool IsOnSaleNow);

/// <summary>A ticket a shopper may choose.</summary>
/// <param name="Id">Identity, used when placing a hold.</param>
/// <param name="Code">Short code, e.g. <c>ADULT</c>.</param>
/// <param name="Name">Display name.</param>
/// <param name="BasePrice">
/// The listed price, or null when a pricing rule decides it. A quote is still what settles the
/// price at checkout; this is what a storefront shows beforehand.
/// </param>
/// <param name="MinPerOrder">Fewest that may be bought at once.</param>
/// <param name="MaxPerOrder">Most that may be bought at once.</param>
public sealed record CatalogTicketTypeResponse(
    Guid Id,
    string Code,
    string Name,
    MoneyDto? BasePrice,
    int MinPerOrder,
    int MaxPerOrder);
