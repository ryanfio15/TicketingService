using Ticketing.Domain.Common;

namespace Ticketing.Domain.Tickets;

/// <summary>Lifecycle of a <see cref="Ticket"/> (docs/design/phase1.md section 10).</summary>
public enum TicketStatus
{
    /// <summary>Valid and not yet used up. The only state a scan can admit from.</summary>
    Issued = 1,

    /// <summary>Used up: redeemed as many times as it allows.</summary>
    Redeemed = 2,

    /// <summary>Invalidated with no money movement (spec section 11).</summary>
    Voided = 3,

    /// <summary>Invalidated because the money went back.</summary>
    Refunded = 4,

    /// <summary>Given up as part of an exchange. Its replacement carries the admission.</summary>
    Exchanged = 5,
}

/// <summary>
/// One admission unit, with an unguessable code (docs/design/phase1.md section 10).
/// </summary>
/// <remarks>
/// <para>
/// One row per unit, not per order line: an order line of four adults issues four tickets, each
/// redeemable, voidable and refundable on its own. That is what makes "refund two of these four"
/// expressible without splitting lines after the fact.
/// </para>
/// <para>
/// <strong>Redemption is deliberately not a method here.</strong> Invariant 2 requires that two
/// concurrent scans of one ticket produce exactly one <c>Accepted</c>, and that is a property of
/// a single guarded UPDATE, not of anything this object can enforce in memory — a load, a check
/// and a save would admit both gates. <see cref="ITicketRepository"/> owns that statement, the
/// same way <c>IInventoryRepository</c> owns the hold statements.
/// </para>
/// <para>
/// What lives here is the shape, the creation rules, and the transitions that are *not* raced
/// for: voiding, refunding, exchanging and reissuing all happen through the admin or after-sale
/// API, one actor at a time, guarded by an ETag.
/// </para>
/// </remarks>
public sealed class Ticket : AggregateRoot
{
    /// <summary>Redemptions a ticket allows unless its product says otherwise.</summary>
    /// <remarks>
    /// Spec section 10: <c>MaxRedemptions</c> defaults to 1, and raising it is how multi-entry
    /// and multi-day passes work "with no special code".
    /// </remarks>
    public const int DefaultMaxRedemptions = 1;

    private Ticket(
        Guid id,
        Guid organizationId,
        Guid orderId,
        Guid orderLineId,
        Guid slotId,
        Guid ticketTypeId,
        TicketCode code,
        DateTimeOffset validFrom,
        DateTimeOffset validTo,
        int maxRedemptions,
        DateTimeOffset issuedAt,
        Guid? exchangedFromTicketId) : base(id)
    {
        OrganizationId = organizationId;
        OrderId = orderId;
        OrderLineId = orderLineId;
        SlotId = slotId;
        TicketTypeId = ticketTypeId;
        Code = code.Value;
        ValidFrom = validFrom;
        ValidTo = validTo;
        MaxRedemptions = maxRedemptions;
        IssuedAt = issuedAt;
        ExchangedFromTicketId = exchangedFromTicketId;
        Status = TicketStatus.Issued;
        Version = 1;
        RedemptionCount = 0;
        UpdatedAt = issuedAt;
    }

    private Ticket()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The order that bought this admission.</summary>
    public Guid OrderId { get; private set; }

    /// <summary>The line it was issued from, so a refund by line can find its tickets.</summary>
    public Guid OrderLineId { get; private set; }

    /// <summary>The slot being admitted to.</summary>
    public Guid SlotId { get; private set; }

    /// <summary>Which admission category, for gate display and reporting.</summary>
    public Guid TicketTypeId { get; private set; }

    /// <summary>The admission code. Unique across the system.</summary>
    public string Code { get; private set; } = string.Empty;

    /// <summary>Current lifecycle state.</summary>
    public TicketStatus Status { get; private set; }

    /// <summary>
    /// Which issue of this ticket is current. A reissue increments it, so the barcode a buyer
    /// already holds stops verifying (spec section 10: scanning the old one is
    /// <c>Superseded</c>).
    /// </summary>
    public int Version { get; private set; }

    /// <summary>How many times it has been admitted.</summary>
    public int RedemptionCount { get; private set; }

    /// <summary>How many times it may be admitted in total.</summary>
    public int MaxRedemptions { get; private set; }

    /// <summary>Earliest admission instant, in UTC.</summary>
    public DateTimeOffset ValidFrom { get; private set; }

    /// <summary>Latest admission instant, in UTC.</summary>
    public DateTimeOffset ValidTo { get; private set; }

    /// <summary>When it was issued, in UTC.</summary>
    public DateTimeOffset IssuedAt { get; private set; }

    /// <summary>
    /// When this ticket last changed, in UTC.
    /// </summary>
    /// <remarks>
    /// Exists for the offline manifest. Spec section 10 has scanners pull <c>?since=</c> deltas
    /// "every few seconds while online", and a delta needs something to compare against:
    /// <c>RowVersion</c> orders changes but is not a time, and <c>IssuedAt</c> never moves. The
    /// redemption statement maintains this too, so a scan makes the ticket appear in the next
    /// delta — which is how a second gate learns about the first gate's admission.
    /// </remarks>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>
    /// The ticket this one replaced, when it came from an exchange. The chain lets support and
    /// reporting trace any admission back to the original sale (spec section 11).
    /// </summary>
    public Guid? ExchangedFromTicketId { get; private set; }

    /// <summary>Why it was voided, when it was.</summary>
    public string? VoidReason { get; private set; }

    /// <summary>Issues a ticket for one admission unit.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="orderId">The confirmed order. Must not be empty.</param>
    /// <param name="orderLineId">The line being issued from. Must not be empty.</param>
    /// <param name="slotId">The slot admitted to. Must not be empty.</param>
    /// <param name="ticketTypeId">The admission category. Must not be empty.</param>
    /// <param name="validFrom">Start of the entry window.</param>
    /// <param name="validTo">End of the entry window. Must be after <paramref name="validFrom"/>.</param>
    /// <param name="issuedAt">When issuance happens.</param>
    /// <param name="maxRedemptions">Admissions allowed. At least one.</param>
    /// <param name="exchangedFromTicketId">The ticket replaced, for an exchange.</param>
    /// <param name="id">The ticket's id, when it was chosen beforehand. Otherwise a new one.</param>
    /// <returns>The ticket, or a validation error.</returns>
    public static Result<Ticket> Issue(
        Guid organizationId,
        Guid orderId,
        Guid orderLineId,
        Guid slotId,
        Guid ticketTypeId,
        DateTimeOffset validFrom,
        DateTimeOffset validTo,
        DateTimeOffset issuedAt,
        int maxRedemptions = DefaultMaxRedemptions,
        Guid? exchangedFromTicketId = null,
        Guid? id = null)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<Ticket>.Failure(TicketErrors.OrganizationRequired);
        }

        if (orderId == Guid.Empty || orderLineId == Guid.Empty)
        {
            return Result<Ticket>.Failure(TicketErrors.OrderRequired);
        }

        if (slotId == Guid.Empty)
        {
            return Result<Ticket>.Failure(TicketErrors.SlotRequired);
        }

        if (ticketTypeId == Guid.Empty)
        {
            return Result<Ticket>.Failure(TicketErrors.TicketTypeRequired);
        }

        if (validTo <= validFrom)
        {
            // A window that has already closed, or closes at the instant it opens, admits
            // nobody. Issuing one would sell an admission that can never be used.
            return Result<Ticket>.Failure(TicketErrors.ValidityWindowInvalid);
        }

        if (maxRedemptions < 1)
        {
            return Result<Ticket>.Failure(TicketErrors.MaxRedemptionsInvalid);
        }

        return Result<Ticket>.Success(new Ticket(
            id ?? RoutedId.CreateBeside(slotId),
            organizationId,
            orderId,
            orderLineId,
            slotId,
            ticketTypeId,
            TicketCode.Create(),
            validFrom,
            validTo,
            maxRedemptions,
            issuedAt,
            exchangedFromTicketId));
    }

    /// <summary>Invalidates the ticket with no money movement (spec section 11).</summary>
    /// <param name="reason">Why, for the audit trail. Required.</param>
    /// <param name="at">When, from the caller's TimeProvider (CLAUDE.md: never UtcNow here).</param>
    /// <returns>Success, or a state or validation error.</returns>
    /// <remarks>
    /// Refused once the ticket has been admitted: spec section 11 says after-sale actions do not
    /// apply to a redeemed ticket by default, and voiding one that already got somebody through
    /// the gate rewrites history rather than changing anything.
    /// </remarks>
    public Result Void(string? reason, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return Result.Failure(TicketErrors.VoidReasonRequired);
        }

        if (Status == TicketStatus.Voided)
        {
            return Result.Success();
        }

        // Redemption is checked first on purpose. A single-entry ticket that has been used sits
        // at Redeemed, so a status check alone would answer "not voidable" to an operator whose
        // actual problem is that somebody already walked in on it.
        if (RedemptionCount > 0)
        {
            return Result.Failure(TicketErrors.AlreadyRedeemed);
        }

        if (Status != TicketStatus.Issued)
        {
            return Result.Failure(TicketErrors.NotVoidable);
        }

        Status = TicketStatus.Voided;
        VoidReason = reason.Trim();
        UpdatedAt = at;

        return Result.Success();
    }

    /// <summary>Marks the ticket invalid because its money went back.</summary>
    /// <returns>Success, or a state error.</returns>
    /// <remarks>
    /// Idempotent, because a refund's three steps can be retried after a crash between them and
    /// the second attempt must not fail on a ticket it already marked.
    /// </remarks>
    public Result MarkRefunded(DateTimeOffset at)
    {
        if (Status == TicketStatus.Refunded)
        {
            return Result.Success();
        }

        if (RedemptionCount > 0)
        {
            return Result.Failure(TicketErrors.AlreadyRedeemed);
        }

        if (Status != TicketStatus.Issued)
        {
            return Result.Failure(TicketErrors.NotRefundable);
        }

        Status = TicketStatus.Refunded;
        UpdatedAt = at;

        return Result.Success();
    }

    /// <summary>Whether the ticket can still be given up in an exchange.</summary>
    /// <returns>Success, or why not.</returns>
    public Result CheckExchangeable()
    {
        if (RedemptionCount > 0)
        {
            return Result.Failure(TicketErrors.AlreadyRedeemed);
        }

        return Status == TicketStatus.Issued
            ? Result.Success()
            : Result.Failure(TicketErrors.NotExchangeable);
    }

    /// <summary>Marks the ticket given up as part of an exchange.</summary>
    /// <returns>Success, or a state error.</returns>
    public Result MarkExchanged(DateTimeOffset at)
    {
        if (Status == TicketStatus.Exchanged)
        {
            return Result.Success();
        }

        var exchangeable = CheckExchangeable();
        if (exchangeable.IsFailure)
        {
            return exchangeable;
        }

        Status = TicketStatus.Exchanged;
        UpdatedAt = at;

        return Result.Success();
    }

    /// <summary>Reissues the ticket, retiring the barcode already in circulation.</summary>
    /// <returns>Success, or a state error.</returns>
    /// <remarks>
    /// Spec section 10: a lost or forwarded ticket is reissued by incrementing
    /// <see cref="Version"/>, after which the old barcode scans as <c>Superseded</c>. The code
    /// itself is unchanged, so a reissue does not break anything holding the code — only the
    /// signed payload, which carries the version.
    /// </remarks>
    public Result Reissue(DateTimeOffset at)
    {
        if (Status != TicketStatus.Issued)
        {
            return Result.Failure(TicketErrors.NotReissuable);
        }

        if (RedemptionCount >= MaxRedemptions)
        {
            return Result.Failure(TicketErrors.AlreadyRedeemed);
        }

        Version++;
        UpdatedAt = at;

        return Result.Success();
    }
}

/// <summary>Errors raised by tickets and redemption.</summary>
public static class TicketErrors
{
    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "TICKET_ORGANIZATION_REQUIRED",
        "A ticket must belong to an organization.");

    /// <summary>No owning order or line was supplied.</summary>
    public static readonly Error OrderRequired = new(
        "TICKET_ORDER_REQUIRED",
        "A ticket must belong to an order and a line.");

    /// <summary>No slot was supplied.</summary>
    public static readonly Error SlotRequired = new(
        "TICKET_SLOT_REQUIRED",
        "A ticket must admit to a slot.");

    /// <summary>No ticket type was supplied.</summary>
    public static readonly Error TicketTypeRequired = new(
        "TICKET_TICKET_TYPE_REQUIRED",
        "A ticket must have an admission category.");

    /// <summary>The entry window ends at or before it starts.</summary>
    public static readonly Error ValidityWindowInvalid = new(
        "TICKET_VALIDITY_WINDOW_INVALID",
        "A ticket's validity must end after it starts.");

    /// <summary>Fewer than one admission was allowed.</summary>
    public static readonly Error MaxRedemptionsInvalid = new(
        "TICKET_MAX_REDEMPTIONS_INVALID",
        "A ticket must allow at least one redemption.");

    /// <summary>The scanned or supplied code is not a ticket code at all.</summary>
    public static readonly Error CodeMalformed = new(
        "TICKET_CODE_MALFORMED",
        "That is not a ticket code.");

    /// <summary>A void was attempted with no reason.</summary>
    public static readonly Error VoidReasonRequired = new(
        "TICKET_VOID_REASON_REQUIRED",
        "Voiding a ticket requires a reason.");

    /// <summary>The ticket is not in a state that can be voided.</summary>
    public static readonly Error NotVoidable = new(
        "TICKET_NOT_VOIDABLE",
        "This ticket can no longer be voided.");

    /// <summary>The ticket is not in a state that can be refunded.</summary>
    public static readonly Error NotRefundable = new(
        "TICKET_NOT_REFUNDABLE",
        "This ticket can no longer be refunded.");

    /// <summary>The ticket is not in a state that can be exchanged.</summary>
    public static readonly Error NotExchangeable = new(
        "TICKET_NOT_EXCHANGEABLE",
        "This ticket can no longer be exchanged.");

    /// <summary>The ticket is not in a state that can be reissued.</summary>
    public static readonly Error NotReissuable = new(
        "TICKET_NOT_REISSUABLE",
        "This ticket can no longer be reissued.");

    /// <summary>A scan arrived without identifying its device.</summary>
    public static readonly Error DeviceRequired = new(
        "TICKET_DEVICE_REQUIRED",
        "A scan must say which device it came from.");

    /// <summary>A gate token carried no venue, so the venue guard cannot be applied.</summary>
    public static readonly Error GateVenueRequired = new(
        "TICKET_GATE_VENUE_REQUIRED",
        "A scanning token must carry the venue the device is stationed at.");

    /// <summary>No such ticket in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "TICKET_NOT_FOUND",
        "No such ticket.");

    /// <summary>A signing key was recorded without all of its parts.</summary>
    public static readonly Error SigningKeyIncomplete = new(
        "TICKET_SIGNING_KEY_INCOMPLETE",
        "A signing key needs an id, a public key and a wrapped private key.");

    /// <summary>The barcode payload could not be parsed or did not verify.</summary>
    public static readonly Error BarcodeInvalid = new(
        "TICKET_BARCODE_INVALID",
        "That barcode is not one this system issued.");

    /// <summary>The ticket has already been through a gate.</summary>
    public static readonly Error AlreadyRedeemed = new(
        "TICKET_ALREADY_REDEEMED",
        "This ticket has already been redeemed.");
}
