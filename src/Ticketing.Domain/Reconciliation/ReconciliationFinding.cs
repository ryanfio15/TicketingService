using Ticketing.Domain.Common;

namespace Ticketing.Domain.Reconciliation;

/// <summary>What kind of discrepancy was found (spec section 12.7).</summary>
public enum ReconciliationFindingKind
{
    /// <summary>
    /// This database records a settled payment or refund the provider does not report.
    /// </summary>
    /// <remarks>
    /// The serious direction. It means money this system believes moved may not have, so an
    /// order may be confirmed and admissions issued against nothing.
    /// </remarks>
    MissingAtProvider = 1,

    /// <summary>
    /// The provider reports a transaction this database has no record of.
    /// </summary>
    /// <remarks>
    /// Usually a payment taken against an order that never confirmed, which is money owed back
    /// to a buyer who has nothing to show for it.
    /// </remarks>
    ExtraAtProvider = 2,

    /// <summary>Both sides have the transaction, for different amounts.</summary>
    AmountMismatch = 3,

    /// <summary>
    /// A pool's <c>Sold</c> counter does not equal the admissions that exist for it.
    /// </summary>
    /// <remarks>
    /// Always a bug, never a timing artefact: both sides are written in the same transaction, so
    /// a difference means some path bypassed one of them.
    /// </remarks>
    InventoryDrift = 4,

    /// <summary>A refund was committed but the provider was never successfully called.</summary>
    /// <remarks>
    /// The gap M5 recorded and deliberately left to this milestone: every refund path writes the
    /// row, commits, then calls the provider, which makes a crash in between recoverable — but
    /// nothing was making the call again. The buyer's admissions are void and their money has not
    /// moved, and the order already reads as refunded, so no other pass would notice.
    /// </remarks>
    RefundStuckPending = 5,
}

/// <summary>
/// One discrepancy for Finance to look at — spec section 12.7 calls these "exceptions".
/// </summary>
/// <remarks>
/// Named <c>Finding</c> rather than <c>Exception</c> because it is not a thrown exception and
/// CA1711 rightly refuses the name. The spec's vocabulary is kept everywhere a person reads it:
/// the API path, the documentation and the operator-facing text all still say "exceptions".
/// </remarks>
/// <remarks>
/// A row rather than a log line, because spec section 12.7 says each check "lists exceptions for
/// Finance" — a count in a log is not something anybody can work through, tick off, or be held
/// to. Findings are deduplicated on <see cref="Fingerprint"/>: a daily job that re-finds the same
/// unresolved problem must not produce a new row every day, or the list becomes unreadable
/// exactly when it matters most.
/// </remarks>
public sealed class ReconciliationFinding : Entity
{
    private ReconciliationFinding(
        Guid id,
        Guid organizationId,
        ReconciliationFindingKind kind,
        string fingerprint,
        string reference,
        string detail,
        decimal? expectedAmount,
        decimal? actualAmount,
        string? currency,
        DateTimeOffset detectedAt) : base(id)
    {
        OrganizationId = organizationId;
        Kind = kind;
        Fingerprint = fingerprint;
        Reference = reference;
        Detail = detail;
        ExpectedAmount = expectedAmount;
        ActualAmount = actualAmount;
        Currency = currency;
        FirstDetectedAt = detectedAt;
        LastDetectedAt = detectedAt;
        OccurrenceCount = 1;
    }

    private ReconciliationFinding()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>What kind of discrepancy this is.</summary>
    public ReconciliationFindingKind Kind { get; private set; }

    /// <summary>
    /// A stable identity for this particular discrepancy, used to deduplicate re-detection.
    /// </summary>
    public string Fingerprint { get; private set; } = string.Empty;

    /// <summary>What the discrepancy is about: a payment reference, a slot id, a refund id.</summary>
    public string Reference { get; private set; } = string.Empty;

    /// <summary>A human-readable explanation.</summary>
    public string Detail { get; private set; } = string.Empty;

    /// <summary>What this system expected, where the check compares amounts.</summary>
    public decimal? ExpectedAmount { get; private set; }

    /// <summary>What the other side reported, where the check compares amounts.</summary>
    public decimal? ActualAmount { get; private set; }

    /// <summary>The currency of the amounts, when there are any.</summary>
    public string? Currency { get; private set; }

    /// <summary>When this discrepancy was first seen.</summary>
    public DateTimeOffset FirstDetectedAt { get; private set; }

    /// <summary>When it was most recently seen.</summary>
    public DateTimeOffset LastDetectedAt { get; private set; }

    /// <summary>How many passes have found it.</summary>
    public int OccurrenceCount { get; private set; }

    /// <summary>When it stopped being found, or was marked resolved. Null while open.</summary>
    public DateTimeOffset? ResolvedAt { get; private set; }

    /// <summary>Who resolved it, or null when a later pass simply stopped finding it.</summary>
    public string? ResolvedBy { get; private set; }

    /// <summary>Whether this is still open.</summary>
    public bool IsOpen => ResolvedAt is null;

    /// <summary>Records a newly found discrepancy.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="kind">What kind it is.</param>
    /// <param name="fingerprint">Stable identity, for deduplication. Required.</param>
    /// <param name="reference">What it is about. Required.</param>
    /// <param name="detail">A readable explanation. Required.</param>
    /// <param name="detectedAt">When the pass found it.</param>
    /// <param name="expectedAmount">What this system expected, if applicable.</param>
    /// <param name="actualAmount">What the other side reported, if applicable.</param>
    /// <param name="currency">The currency of those amounts, if any.</param>
    /// <returns>The exception row, or a validation error.</returns>
    public static Result<ReconciliationFinding> Detect(
        Guid organizationId,
        ReconciliationFindingKind kind,
        string? fingerprint,
        string? reference,
        string? detail,
        DateTimeOffset detectedAt,
        decimal? expectedAmount = null,
        decimal? actualAmount = null,
        string? currency = null)
    {
        if (organizationId == Guid.Empty
            || string.IsNullOrWhiteSpace(fingerprint)
            || string.IsNullOrWhiteSpace(reference)
            || string.IsNullOrWhiteSpace(detail))
        {
            return Result<ReconciliationFinding>.Failure(ReconciliationErrors.Incomplete);
        }

        if (!Enum.IsDefined(kind))
        {
            return Result<ReconciliationFinding>.Failure(ReconciliationErrors.KindInvalid);
        }

        return Result<ReconciliationFinding>.Success(new ReconciliationFinding(
            NewId(),
            organizationId,
            kind,
            fingerprint.Trim(),
            reference.Trim(),
            detail.Trim(),
            expectedAmount,
            actualAmount,
            currency,
            detectedAt));
    }

    /// <summary>Records that a later pass found this same discrepancy again.</summary>
    /// <param name="detectedAt">When the pass ran.</param>
    /// <param name="detail">The latest explanation, which may have more detail than the first.</param>
    /// <returns>Success.</returns>
    /// <remarks>
    /// Re-detecting reopens a resolved exception. If somebody marked it resolved and the problem
    /// is still there, it is not resolved; silently leaving it closed would hide the one case
    /// where a human already looked and got it wrong.
    /// </remarks>
    public Result Redetect(DateTimeOffset detectedAt, string? detail = null)
    {
        LastDetectedAt = detectedAt;
        OccurrenceCount++;
        ResolvedAt = null;
        ResolvedBy = null;

        if (!string.IsNullOrWhiteSpace(detail))
        {
            Detail = detail.Trim();
        }

        return Result.Success();
    }

    /// <summary>Closes the exception.</summary>
    /// <param name="resolvedBy">Who closed it, or null when a pass stopped finding it.</param>
    /// <param name="at">When it was closed.</param>
    /// <returns>Success. Idempotent.</returns>
    public Result Resolve(string? resolvedBy, DateTimeOffset at)
    {
        ResolvedAt = at;
        ResolvedBy = resolvedBy;

        return Result.Success();
    }
}

/// <summary>Error codes raised by reconciliation.</summary>
public static class ReconciliationErrors
{
    /// <summary>An exception row was missing something it cannot be created without.</summary>
    public static readonly Error Incomplete = new(
        "RECONCILIATION_FINDING_INCOMPLETE",
        "A reconciliation exception needs a tenant, a fingerprint, a reference and a detail.");

    /// <summary>The kind was not one of the defined values.</summary>
    public static readonly Error KindInvalid = new(
        "RECONCILIATION_FINDING_KIND_INVALID",
        "That is not a known reconciliation exception kind.");

    /// <summary>No exception with that id exists in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "RECONCILIATION_FINDING_NOT_FOUND",
        "No reconciliation exception with that id exists.");
}
