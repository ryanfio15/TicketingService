namespace Ticketing.Application.Sharding;

/// <summary>One order line to sell.</summary>
/// <param name="Id">The order line.</param>
/// <param name="SlotId">The slot sold.</param>
/// <param name="TicketTypeId">The ticket type sold.</param>
/// <param name="HoldId">The hold protecting the units.</param>
/// <param name="Quantity">How many.</param>
/// <remarks>The daily stock check reads this from the receipts, by these names.</remarks>
public sealed record SoldLine(Guid Id, Guid SlotId, Guid TicketTypeId, Guid HoldId, int Quantity);

/// <summary>Tickets to take back for a refund.</summary>
/// <param name="Reason">Why.</param>
/// <param name="Actor">Who asked for it.</param>
/// <param name="Tickets">The tickets.</param>
public sealed record TakeBack(string Reason, string Actor, IReadOnlyList<ReturnedTicket> Tickets);

/// <summary>One ticket to take back.</summary>
/// <param name="Id">The ticket.</param>
/// <param name="SlotId">Its slot.</param>
/// <param name="HoldId">The hold its unit was sold on, which names the pool.</param>
/// <param name="Price">What was paid for it.</param>
/// <param name="Fee">What is kept of that.</param>
public sealed record ReturnedTicket(Guid Id, Guid SlotId, Guid HoldId, decimal Price, decimal Fee);

/// <summary>Tickets that were voided because their slot was cancelled.</summary>
/// <param name="SlotId">The slot.</param>
/// <param name="Tickets">The tickets, all of one order.</param>
public sealed record VoidedTickets(Guid SlotId, IReadOnlyList<VoidedTicket> Tickets);

/// <summary>One voided ticket.</summary>
/// <param name="Id">The ticket.</param>
/// <param name="LineId">The order line that says what was paid for it.</param>
public sealed record VoidedTicket(Guid Id, Guid LineId);
