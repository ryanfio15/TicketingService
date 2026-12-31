namespace Ticketing.Store.Services;

/// <summary>What a basket's lines are called, so a shopper is not shown identifiers.</summary>
/// <param name="Slots">What each date in the basket is, by slot id.</param>
/// <param name="TicketTypes">What each kind of ticket is called, by ticket type id.</param>
/// <remarks>
/// A line whose id is missing from either is still shown, with a plain fallback. A basket that
/// refused to render because the catalog moved underneath it would be worse than one that says
/// "Ticket" for a line it cannot name: the holds are real and the shopper has to be able to pay.
/// </remarks>
public sealed record BasketNames(
    IReadOnlyDictionary<Guid, BasketSlotName> Slots,
    IReadOnlyDictionary<Guid, string> TicketTypes);

/// <summary>Which event, where, and when, for one date in a basket.</summary>
/// <param name="ProductName">The event.</param>
/// <param name="VenueName">Where it is.</param>
/// <param name="VenueTimeZoneId">
/// The venue's IANA time zone. The basket shows the venue's own clock, because a 19:30 performance
/// is at 19:30 where the venue is, and translating it is how somebody arrives on the wrong evening.
/// </param>
/// <param name="StartsAt">When it starts, as an instant.</param>
public sealed record BasketSlotName(
    string ProductName,
    string VenueName,
    string VenueTimeZoneId,
    DateTimeOffset StartsAt);
