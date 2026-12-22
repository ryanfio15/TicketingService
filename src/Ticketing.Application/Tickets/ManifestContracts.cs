using System.ComponentModel.DataAnnotations;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>One ticket as an offline scanner needs to know it (spec section 10).</summary>
/// <param name="TicketId">Identity, which is what a signed payload carries.</param>
/// <param name="Version">
/// Which issue is current. A scanner holding an older version in its manifest rejects the
/// barcode as superseded without needing the network.
/// </param>
/// <param name="Status">Whether it is still admissible.</param>
/// <param name="RedemptionCount">Entries already used.</param>
/// <param name="MaxRedemptions">Entries allowed.</param>
/// <param name="ValidFrom">Start of its entry window, in UTC.</param>
/// <param name="ValidTo">End of its entry window, in UTC.</param>
/// <param name="UpdatedAt">
/// When this row last changed, so a scanner can ask for deltas with <c>?since=</c> rather than
/// downloading the whole slot every few seconds.
/// </param>
public sealed record ManifestTicket(
    Guid TicketId,
    int Version,
    TicketStatus Status,
    int RedemptionCount,
    int MaxRedemptions,
    DateTimeOffset ValidFrom,
    DateTimeOffset ValidTo,
    DateTimeOffset UpdatedAt);

/// <summary>A slot's manifest, for scanners about to work offline (spec section 10).</summary>
/// <param name="SlotId">The slot.</param>
/// <param name="PublicKeys">
/// The organization's barcode verification keys, so a scanner can check a signature with no
/// network at all. Public halves only; the private key never leaves the service (ADR 0008).
/// </param>
/// <param name="Tickets">The tickets, or those changed since the requested watermark.</param>
/// <param name="AsOf">
/// The server's clock when this was built. A scanner passes it back as <c>since</c>, so deltas
/// are anchored to the server's time rather than the device's, which may be hours out.
/// </param>
public sealed record SlotManifest(
    Guid SlotId,
    IReadOnlyList<ManifestKey> PublicKeys,
    IReadOnlyList<ManifestTicket> Tickets,
    DateTimeOffset AsOf);

/// <summary>A verification key a scanner can check signatures against.</summary>
/// <param name="KeyId">Which key, matching the id inside a payload.</param>
/// <param name="PublicKey">SPKI DER, Base64 encoded.</param>
/// <param name="RetiredAt">
/// When it stopped signing, or null while current. A retired key still verifies, which is what
/// lets a ticket issued before a rotation keep working.
/// </param>
public sealed record ManifestKey(string KeyId, string PublicKey, DateTimeOffset? RetiredAt);

/// <summary>One scan a device performed while offline (spec section 10).</summary>
/// <param name="Token">The signed payload it read, when it read a QR.</param>
/// <param name="Code">The admission code, when it was keyed in.</param>
/// <param name="Version">Which issue a keyed-in code was for.</param>
/// <param name="ScannedAt">
/// When the device scanned it, by the device's clock. Carried rather than assumed, because
/// "earliest scan wins" is decided on these, not on upload order.
/// </param>
/// <param name="Gate">Which gate, if the device knows.</param>
public sealed record OfflineScan(
    string? Token,
    string? Code,
    int? Version,
    DateTimeOffset ScannedAt,
    string? Gate);

/// <summary>A batch of scans a device queued while offline.</summary>
/// <param name="DeviceId">Which device. Required, and recorded on every row.</param>
/// <param name="Scans">What it read, in any order.</param>
public sealed record RedeemBatchRequest(
    [Required(AllowEmptyStrings = false)] string? DeviceId,
    IReadOnlyList<OfflineScan>? Scans);

/// <summary>What the service made of one uploaded scan.</summary>
/// <param name="Token">The payload or code as uploaded, so a device can match the answer up.</param>
/// <param name="Result">The decision.</param>
/// <param name="TicketId">The ticket, when one was found.</param>
/// <param name="Duplicate">
/// Whether this scan lost to an earlier one on the same ticket. Spec section 10: "If two offline
/// gates admitted the same ticket, the earliest scan wins and the duplicate is flagged in the
/// redemption report."
/// </param>
public sealed record BatchScanOutcome(
    string? Token,
    RedemptionResult Result,
    Guid? TicketId,
    bool Duplicate);

/// <summary>What an uploaded batch concluded.</summary>
/// <param name="Accepted">How many scans admitted somebody.</param>
/// <param name="Duplicates">How many lost to an earlier scan of the same ticket.</param>
/// <param name="Rejected">How many were refused for any other reason.</param>
/// <param name="Outcomes">One answer per uploaded scan, in the order they were sent.</param>
public sealed record RedeemBatchResponse(
    int Accepted,
    int Duplicates,
    int Rejected,
    IReadOnlyList<BatchScanOutcome> Outcomes);
