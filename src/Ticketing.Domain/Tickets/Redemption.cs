using Ticketing.Domain.Common;

namespace Ticketing.Domain.Tickets;

/// <summary>
/// What a scan concluded (docs/design/phase1.md section 10).
/// </summary>
/// <remarks>
/// Rejection is a normal outcome rather than an error, so every one of these is reported on a
/// <c>200</c>. A gate needs to tell its operator *why* someone is not getting in — "already
/// redeemed at 19:12, gate 3" settles an argument that "400 Bad Request" starts.
/// </remarks>
public enum RedemptionResult
{
    /// <summary>Admit. The only result that consumed an entry.</summary>
    Accepted = 1,

    /// <summary>Used up already. The response carries when and where.</summary>
    AlreadyRedeemed = 2,

    /// <summary>Invalidated with no money movement.</summary>
    Voided = 3,

    /// <summary>Invalidated because the money went back.</summary>
    Refunded = 4,

    /// <summary>Replaced by a reissue. The holder is showing an old barcode.</summary>
    Superseded = 5,

    /// <summary>Scanned before the entry window opened.</summary>
    NotYetValid = 6,

    /// <summary>Scanned after the entry window closed.</summary>
    Expired = 7,

    /// <summary>A real ticket, but not for this venue.</summary>
    WrongVenue = 8,

    /// <summary>A real ticket, but exchanged away or otherwise not for this slot.</summary>
    WrongSlot = 9,

    /// <summary>No ticket with that code.</summary>
    NotFound = 10,

    /// <summary>The barcode did not parse or did not verify.</summary>
    InvalidSignature = 11,
}

/// <summary>
/// One scan, accepted or not (docs/design/phase1.md section 10).
/// </summary>
/// <remarks>
/// Written for every scan, including rejections, because the rejections are what a gate report
/// is made of: how many people were turned away, at which gate, and why. A row only for accepted
/// scans would make the one question anybody asks after a bad night unanswerable.
/// </remarks>
public sealed class Redemption : Entity
{
    private Redemption(
        Guid id,
        Guid organizationId,
        Guid? ticketId,
        string scannedCode,
        RedemptionResult result,
        string deviceId,
        string? gate,
        bool dryRun,
        DateTimeOffset scannedAt) : base(id)
    {
        OrganizationId = organizationId;
        TicketId = ticketId;
        ScannedCode = scannedCode;
        Result = result;
        DeviceId = deviceId;
        Gate = gate;
        DryRun = dryRun;
        ScannedAt = scannedAt;
    }

    private Redemption()
    {
    }

    /// <summary>Owning tenant.</summary>
    /// <remarks>
    /// <see cref="Guid.Empty"/> when the scan matched no ticket: there is no tenant to attribute
    /// it to, and guessing one from the scanner's token would file another organization's junk
    /// scans under the wrong name.
    /// </remarks>
    public Guid OrganizationId { get; private set; }

    /// <summary>The ticket scanned, or null when nothing matched.</summary>
    public Guid? TicketId { get; private set; }

    /// <summary>
    /// What was scanned, as read. Kept even when it matched nothing, because a gate reporting
    /// "lots of codes that are not ours" is reporting something worth seeing.
    /// </summary>
    public string ScannedCode { get; private set; } = string.Empty;

    /// <summary>What the scan concluded.</summary>
    public RedemptionResult Result { get; private set; }

    /// <summary>Which device scanned it.</summary>
    public string DeviceId { get; private set; } = string.Empty;

    /// <summary>Which gate, when the device reported one.</summary>
    public string? Gate { get; private set; }

    /// <summary>
    /// Whether this was a check rather than an admission. A dry run never consumes an entry.
    /// </summary>
    public bool DryRun { get; private set; }

    /// <summary>When it was scanned, in UTC.</summary>
    public DateTimeOffset ScannedAt { get; private set; }

    /// <summary>Records a scan.</summary>
    /// <param name="organizationId">The ticket's tenant, or empty when nothing matched.</param>
    /// <param name="ticketId">The ticket, or null when nothing matched.</param>
    /// <param name="scannedCode">What was scanned. Truncated to fit the column.</param>
    /// <param name="result">What the scan concluded.</param>
    /// <param name="deviceId">The scanning device. Required.</param>
    /// <param name="gate">The gate, if reported.</param>
    /// <param name="dryRun">Whether this was a check rather than an admission.</param>
    /// <param name="scannedAt">When it happened.</param>
    /// <returns>The row, or a validation error.</returns>
    public static Result<Redemption> Record(
        Guid organizationId,
        Guid? ticketId,
        string? scannedCode,
        RedemptionResult result,
        string? deviceId,
        string? gate,
        bool dryRun,
        DateTimeOffset scannedAt)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return Result<Redemption>.Failure(TicketErrors.DeviceRequired);
        }

        // Codes are fixed width, but what a scanner reads may be anything at all. Truncated
        // rather than rejected: a junk scan still belongs in the gate report, and failing to
        // record it would hide exactly the noise somebody is trying to diagnose.
        var scanned = (scannedCode ?? string.Empty).Trim();
        if (scanned.Length > MaxScannedCodeLength)
        {
            scanned = scanned[..MaxScannedCodeLength];
        }

        return Result<Redemption>.Success(new Redemption(
            NewId(),
            organizationId,
            ticketId,
            scanned,
            result,
            deviceId.Trim(),
            string.IsNullOrWhiteSpace(gate) ? null : gate.Trim(),
            dryRun,
            scannedAt));
    }

    /// <summary>Longest scanned value kept, in characters.</summary>
    public const int MaxScannedCodeLength = 512;
}
