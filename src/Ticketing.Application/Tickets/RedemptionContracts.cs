using System.ComponentModel.DataAnnotations;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>A scan, as a gate reports it (docs/design/phase1.md section 10).</summary>
/// <param name="Token">
/// The signed payload read from a QR. Preferred over <paramref name="Code"/>: it proves the
/// barcode came from this system before anything touches the database.
/// </param>
/// <param name="Code">
/// The admission code, for a ticket keyed in by hand or read from a printed code. Carries no
/// proof of origin, so it is checked against the table alone.
/// </param>
/// <param name="Version">
/// Which issue a keyed-in code is for. Ignored when a token is supplied, since the payload
/// carries its own. Defaults to the current issue when omitted.
/// </param>
/// <param name="DeviceId">Which device scanned. Required, and recorded on every scan.</param>
/// <param name="Gate">Which gate, if the device knows.</param>
/// <param name="DryRun">
/// Check without admitting. Support uses this to answer "is this ticket any good" without
/// spending the entry it is asking about.
/// </param>
public sealed record RedeemRequest(
    string? Token,
    string? Code,
    int? Version,
    [Required(AllowEmptyStrings = false)] string? DeviceId,
    string? Gate,
    bool DryRun = false);

/// <summary>What a gate should do, and why.</summary>
/// <param name="Result">The decision. Always reported on a 200.</param>
/// <param name="TicketId">The ticket, when one was found.</param>
/// <param name="TicketTypeId">Its admission category, for the gate's display.</param>
/// <param name="RemainingEntries">
/// Entries left after this one, for multi-entry passes. Null unless the scan was accepted.
/// </param>
/// <param name="FirstScannedAt">
/// When the ticket was first admitted, for <see cref="RedemptionResult.AlreadyRedeemed"/>. This
/// is what settles an argument at the gate.
/// </param>
/// <param name="FirstScannedGate">Where it was first admitted, if that gate reported one.</param>
public sealed record RedemptionOutcome(
    RedemptionResult Result,
    Guid? TicketId,
    Guid? TicketTypeId,
    int? RemainingEntries,
    DateTimeOffset? FirstScannedAt,
    string? FirstScannedGate);
