using System.ComponentModel.DataAnnotations;
using Ticketing.Domain.Inventory;

namespace Ticketing.Application.Inventory;

/// <summary>Request to hold units of a slot.</summary>
/// <param name="TicketTypeId">Which admission category to hold.</param>
/// <param name="Quantity">How many units. At least one.</param>
public sealed record PlaceHoldRequest(
    [property: Required] Guid TicketTypeId,
    [property: Range(1, int.MaxValue)] int Quantity);

/// <summary>A hold that was successfully placed.</summary>
/// <param name="Id">The hold id, used to release or convert it.</param>
/// <param name="SlotId">The slot being held.</param>
/// <param name="TicketTypeId">The admission category held.</param>
/// <param name="Quantity">Units held.</param>
/// <param name="Status">Lifecycle state. Always <c>Active</c> on creation.</param>
/// <param name="ExpiresAt">When the units return to the pool if nothing happens, in UTC.</param>
/// <param name="Remaining">
/// Units left after this hold, observed inside the statement that took them.
/// </param>
public sealed record HoldResponse(
    Guid Id,
    Guid SlotId,
    Guid TicketTypeId,
    int Quantity,
    HoldStatus Status,
    DateTimeOffset ExpiresAt,
    int Remaining);

/// <summary>Request to change how many units of a slot exist.</summary>
/// <param name="Capacity">
/// The new capacity. Raising it always succeeds; lowering it is refused if units already held or
/// sold would be stranded.
/// </param>
public sealed record SetCapacityRequest([property: Range(0, int.MaxValue)] int Capacity);

/// <summary>A slot's current, advisory availability.</summary>
/// <param name="SlotId">The slot.</param>
/// <param name="Capacity">Units that exist.</param>
/// <param name="Held">Units inside an active hold.</param>
/// <param name="Sold">Units sold.</param>
/// <param name="Available">Units a buyer could still take.</param>
/// <remarks>
/// Every number here is advisory. The hold statement is the only authority, so a client must
/// handle a 409 even when this said units remained (spec section 6).
/// </remarks>
public sealed record AvailabilityResponse(
    Guid SlotId,
    int Capacity,
    int Held,
    int Sold,
    int Available);
