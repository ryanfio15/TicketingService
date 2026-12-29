using Ticketing.Domain.Common;

namespace Ticketing.Domain.Orders;

/// <summary>Where an exchange is in its life (docs/design/phase1.md section 11).</summary>
public enum ExchangeStatus
{
    /// <summary>
    /// Priced and holding units on the target slot, waiting for the buyer to pay the difference.
    /// </summary>
    AwaitingPayment = 1,

    /// <summary>Done: old tickets given up, new ones issued.</summary>
    Applied = 2,

    /// <summary>
    /// Abandoned. Either the buyer never paid and the hold lapsed, or the attempt was given up.
    /// The original tickets were never touched.
    /// </summary>
    Cancelled = 3,
}

/// <summary>
/// Moving admissions from one slot to another (docs/design/phase1.md section 11).
/// </summary>
/// <remarks>
/// <para>
/// An aggregate rather than a method because an exchange that costs money cannot finish inside
/// one request. Spec section 11 step 3 collects the difference "through the same payment saga as
/// checkout", so between pricing it and applying it there is a buyer entering card details, a
/// provider webhook, and everything that can go wrong in between. Something has to remember what
/// was agreed, and it cannot be the request.
/// </para>
/// <para>
/// Until it is applied the original tickets are untouched. That is the property worth protecting:
/// a buyer who abandons an exchange halfway must still be able to use what they already bought,
/// so the old admissions stay valid and the *new* units are the ones held speculatively.
/// </para>
/// </remarks>
public sealed class Exchange : AggregateRoot
{
    private readonly List<ExchangedTicket> _surrendered = [];

    private Exchange(
        Guid id,
        Guid organizationId,
        Guid orderId,
        Guid targetSlotId,
        Guid targetTicketTypeId,
        Guid holdId,
        int quantity,
        decimal surrenderedValue,
        decimal replacementValue,
        decimal fee,
        string currency,
        string requestedBy,
        DateTimeOffset createdAt) : base(id)
    {
        OrganizationId = organizationId;
        OrderId = orderId;
        TargetSlotId = targetSlotId;
        TargetTicketTypeId = targetTicketTypeId;
        HoldId = holdId;
        Quantity = quantity;
        SurrenderedValue = surrenderedValue;
        ReplacementValue = replacementValue;
        Fee = fee;
        Currency = currency;
        RequestedBy = requestedBy;
        CreatedAt = createdAt;
        Status = ExchangeStatus.AwaitingPayment;
    }

    private Exchange()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The order whose tickets are being exchanged, and which gains the new lines.</summary>
    public Guid OrderId { get; private set; }

    /// <summary>The slot being moved to.</summary>
    public Guid TargetSlotId { get; private set; }

    /// <summary>The admission category being moved to.</summary>
    public Guid TargetTicketTypeId { get; private set; }

    /// <summary>The hold protecting the target units until this is applied or abandoned.</summary>
    public Guid HoldId { get; private set; }

    /// <summary>How many admissions are moving.</summary>
    public int Quantity { get; private set; }

    /// <summary>
    /// What the surrendered tickets were sold for, from their lines' frozen prices (invariant 4).
    /// </summary>
    public decimal SurrenderedValue { get; private set; }

    /// <summary>What the replacement admissions price at today.</summary>
    public decimal ReplacementValue { get; private set; }

    /// <summary>The product's exchange fee.</summary>
    public decimal Fee { get; private set; }

    /// <summary>
    /// What the buyer owes. Positive means they pay before this applies; negative means money
    /// goes back to them; zero means it applies straight away.
    /// </summary>
    public decimal Difference => ReplacementValue + Fee - SurrenderedValue;

    /// <summary>ISO 4217 code, matching the order.</summary>
    public string Currency { get; private set; } = string.Empty;

    /// <summary>Who asked for it.</summary>
    public string RequestedBy { get; private set; } = string.Empty;

    /// <summary>Where it is in its life.</summary>
    public ExchangeStatus Status { get; private set; }

    /// <summary>When it was requested, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When it was applied, in UTC.</summary>
    public DateTimeOffset? AppliedAt { get; private set; }

    /// <summary>Why it was abandoned, when it was.</summary>
    public string? CancelledReason { get; private set; }

    /// <summary>The admissions being given up.</summary>
    public IReadOnlyCollection<ExchangedTicket> Surrendered => _surrendered;

    /// <summary>Starts an exchange, with the target units already held.</summary>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="orderId">The order being exchanged against.</param>
    /// <param name="targetSlotId">The slot moved to.</param>
    /// <param name="targetTicketTypeId">The admission category moved to.</param>
    /// <param name="holdId">The hold on the target units.</param>
    /// <param name="quantity">How many admissions move.</param>
    /// <param name="surrenderedValue">Frozen value of what is given up.</param>
    /// <param name="replacementValue">Today's price for the replacements.</param>
    /// <param name="fee">The product's exchange fee.</param>
    /// <param name="currency">ISO 4217 code.</param>
    /// <param name="requestedBy">Who asked.</param>
    /// <param name="createdAt">When.</param>
    /// <returns>The exchange, or a validation error.</returns>
    public static Result<Exchange> Start(
        Guid organizationId,
        Guid orderId,
        Guid targetSlotId,
        Guid targetTicketTypeId,
        Guid holdId,
        int quantity,
        decimal surrenderedValue,
        decimal replacementValue,
        decimal fee,
        string currency,
        string? requestedBy,
        DateTimeOffset createdAt)
    {
        if (organizationId == Guid.Empty
            || orderId == Guid.Empty
            || targetSlotId == Guid.Empty
            || targetTicketTypeId == Guid.Empty
            || holdId == Guid.Empty)
        {
            return Result<Exchange>.Failure(ExchangeErrors.Incomplete);
        }

        if (quantity <= 0)
        {
            return Result<Exchange>.Failure(ExchangeErrors.QuantityInvalid);
        }

        if (surrenderedValue < 0m || replacementValue < 0m || fee < 0m)
        {
            return Result<Exchange>.Failure(ExchangeErrors.AmountsInvalid);
        }

        if (string.IsNullOrWhiteSpace(requestedBy))
        {
            return Result<Exchange>.Failure(ExchangeErrors.Incomplete);
        }

        return Result<Exchange>.Success(new Exchange(
            RoutedId.CreateBeside(orderId),
            organizationId,
            orderId,
            targetSlotId,
            targetTicketTypeId,
            holdId,
            quantity,
            surrenderedValue,
            replacementValue,
            fee,
            currency,
            requestedBy.Trim(),
            createdAt));
    }

    /// <summary>Records a ticket as being given up by this exchange.</summary>
    /// <param name="ticketId">The admission surrendered.</param>
    public void Surrender(Guid ticketId)
    {
        if (_surrendered.Exists(t => t.TicketId == ticketId))
        {
            return;
        }

        _surrendered.Add(new ExchangedTicket(ticketId));
    }

    /// <summary>Marks the exchange done.</summary>
    /// <param name="appliedAt">When it was applied.</param>
    /// <returns>Success, or a state error.</returns>
    /// <remarks>
    /// Idempotent. A redelivered top-up webhook reaches this twice, and the second must not try
    /// to issue a second set of admissions.
    /// </remarks>
    public Result Apply(DateTimeOffset appliedAt)
    {
        if (Status == ExchangeStatus.Applied)
        {
            return Result.Success();
        }

        if (Status != ExchangeStatus.AwaitingPayment)
        {
            return Result.Failure(ExchangeErrors.InvalidState);
        }

        Status = ExchangeStatus.Applied;
        AppliedAt = appliedAt;

        return Result.Success();
    }

    /// <summary>Abandons the exchange, leaving the original tickets as they were.</summary>
    /// <param name="reason">Why.</param>
    /// <returns>Success, or a state error when it has already been applied.</returns>
    public Result Cancel(string? reason)
    {
        if (Status == ExchangeStatus.Cancelled)
        {
            return Result.Success();
        }

        if (Status == ExchangeStatus.Applied)
        {
            // Undoing an applied exchange means taking back admissions somebody now holds. That
            // is a new exchange or a void, not a cancellation of this one.
            return Result.Failure(ExchangeErrors.InvalidState);
        }

        Status = ExchangeStatus.Cancelled;
        CancelledReason = string.IsNullOrWhiteSpace(reason) ? "Abandoned." : reason.Trim();

        return Result.Success();
    }
}

/// <summary>One admission given up by an exchange.</summary>
/// <param name="TicketId">The ticket surrendered.</param>
public sealed record ExchangedTicket(Guid TicketId);

/// <summary>Errors raised by exchanges.</summary>
public static class ExchangeErrors
{
    /// <summary>A required identifier or requester was missing.</summary>
    public static readonly Error Incomplete = new(
        "EXCHANGE_INCOMPLETE",
        "An exchange needs an order, a target slot and ticket type, a hold and a requester.");

    /// <summary>Fewer than one admission was being exchanged.</summary>
    public static readonly Error QuantityInvalid = new(
        "EXCHANGE_QUANTITY_INVALID",
        "An exchange must move at least one admission.");

    /// <summary>A value or fee was negative.</summary>
    public static readonly Error AmountsInvalid = new(
        "EXCHANGE_AMOUNTS_INVALID",
        "Exchange values and fees cannot be negative.");

    /// <summary>The exchange is not in a state that allows the transition.</summary>
    public static readonly Error InvalidState = new(
        "EXCHANGE_INVALID_STATE",
        "This exchange can no longer change that way.");

    /// <summary>The tickets are being replaced in other databases.</summary>
    public static readonly Error InProgress = new(
        "EXCHANGE_IN_PROGRESS",
        "The exchange is still being finished. Look at the order's tickets again in a minute.");

    /// <summary>The tickets given up are for events in different databases.</summary>
    public static readonly Error OneEventAtATime = new(
        "EXCHANGE_ONE_EVENT_AT_A_TIME",
        "These tickets are for different events. Exchange the tickets of one event at a time.");

    /// <summary>The target slot has no units left.</summary>
    public static readonly Error TargetUnavailable = new(
        "EXCHANGE_TARGET_UNAVAILABLE",
        "The slot being exchanged into has no units left.");

    /// <summary>The named tickets are not all on the named order.</summary>
    public static readonly Error TicketsNotOnOrder = new(
        "EXCHANGE_TICKETS_NOT_ON_ORDER",
        "Every ticket in an exchange must belong to the order being exchanged.");

    /// <summary>No tickets were named.</summary>
    public static readonly Error NoTickets = new(
        "EXCHANGE_NO_TICKETS",
        "An exchange must name at least one ticket to give up.");

    /// <summary>No such exchange.</summary>
    public static readonly Error NotFound = new(
        "EXCHANGE_NOT_FOUND",
        "No such exchange.");
}
