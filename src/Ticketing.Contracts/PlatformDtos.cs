namespace Ticketing.Contracts;

/// <summary>An organization on this deployment, as the platform plane reports it (ADR 0031).</summary>
/// <param name="Id">
/// Identity. This is the value a member's <c>org_id</c> claim must carry; a mismatch between the
/// two is the silent failure ADR 0002 was written about, so it is shown rather than hidden.
/// </param>
/// <param name="Name">Display name.</param>
/// <param name="Status">Active or Suspended.</param>
/// <param name="VenueCount">How many venues it has.</param>
/// <param name="ProductCount">How many events it has, counted across every database.</param>
/// <remarks>
/// There is no creation date, because entities here do not carry one. Where an organization came
/// from is recorded in the audit trail instead: seeding writes an entry so the trail has no
/// unexplained origin (ADR 0002), and the provisioning command of ADR 0030 writes one saying who
/// asked and why. Reading that is a separate screen, not a field invented here.
/// </remarks>
public sealed record PlatformOrganizationResponse(
    Guid Id,
    string Name,
    string Status,
    int VenueCount,
    int ProductCount);

/// <summary>A venue belonging to one organization.</summary>
/// <param name="Id">Identity.</param>
/// <param name="Name">Display name.</param>
/// <param name="TimeZoneId">IANA time zone its sales windows are expressed in.</param>
/// <param name="MaxCapacity">Largest capacity a slot here may have.</param>
public sealed record PlatformVenueResponse(Guid Id, string Name, string TimeZoneId, int MaxCapacity);

/// <summary>An event belonging to one organization.</summary>
/// <param name="Id">Identity.</param>
/// <param name="VenueId">The venue it runs at.</param>
/// <param name="Name">Display name.</param>
/// <param name="Kind">Event, TimedAdmission, Class or Reservation.</param>
/// <param name="Status">Draft, Published or Archived.</param>
/// <param name="Shard">
/// Which database holds it. Shown because "where is this event?" is a question only the platform
/// plane can answer, and it is the first thing worth knowing when one is slow or being moved.
/// </param>
/// <param name="SlotCount">How many occurrences it has.</param>
public sealed record PlatformProductResponse(
    Guid Id,
    Guid VenueId,
    string Name,
    string Kind,
    string Status,
    string Shard,
    int SlotCount);

/// <summary>One occurrence of an event, with its inventory.</summary>
/// <param name="Id">Identity.</param>
/// <param name="StartsAt">When it starts, in UTC.</param>
/// <param name="EndsAt">When it ends, in UTC.</param>
/// <param name="Status">Scheduled or Cancelled.</param>
/// <param name="Capacity">Units the slot holds, across its shared pool and any channel allotments.</param>
/// <param name="Held">Units held by baskets that have not been paid for.</param>
/// <param name="Sold">Units sold.</param>
/// <remarks>
/// The three counters are the slot's totals, summed over every pool it has. An allotment's units
/// are carved out of the shared pool rather than added to it, so a slot with allotments has several
/// pools and one unchanged capacity.
/// </remarks>
public sealed record PlatformSlotResponse(
    Guid Id,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string Status,
    int Capacity,
    int Held,
    int Sold);
