using Ticketing.Domain.Common;

namespace Ticketing.Domain.Orders;

/// <summary>Where a refund is in its three steps (docs/design/phase1.md section 11).</summary>
public enum RefundStatus
{
    /// <summary>Recorded, tickets already invalid, provider not yet called.</summary>
    Pending = 1,

    /// <summary>The provider returned the money.</summary>
    Succeeded = 2,

    /// <summary>The provider refused. Money is owed and a human has to look.</summary>
    Failed = 3,
}

/// <summary>
/// Money going back for specific tickets (docs/design/phase1.md section 11).
/// </summary>
/// <remarks>
/// <para>
/// Its own aggregate rather than a field on the order, because a refund has a lifecycle the
/// order does not: it is recorded, then attempted at the provider, then settles or fails. Spec
/// section 11 splits those into three steps precisely so a crash between them is recoverable,
/// and that is only expressible if the attempt has somewhere to live.
/// </para>
/// <para>
/// The id doubles as the provider's idempotency key, so retrying step 2 after any failure
/// refunds once rather than twice. That is the whole reason the row is written before the
/// gateway is called rather than after.
/// </para>
/// </remarks>
public sealed class Refund : AggregateRoot
{
    private Refund(
        Guid id,
        Guid organizationId,
        Guid orderId,
        string reason,
        decimal amount,
        decimal fee,
        string currency,
        string requestedBy,
        DateTimeOffset createdAt) : base(id)
    {
        OrganizationId = organizationId;
        OrderId = orderId;
        Reason = reason;
        Amount = amount;
        Fee = fee;
        Currency = currency;
        RequestedBy = requestedBy;
        CreatedAt = createdAt;
        Status = RefundStatus.Pending;
    }

    private Refund()
    {
    }

    private readonly List<RefundTicket> _tickets = [];

    /// <summary>Which admissions this refund invalidated.</summary>
    /// <remarks>
    /// Stored rather than derived from ticket status, because a ticket can only say *that* it was
    /// refunded, not by which of several refunds — and "what did this refund cover" is the
    /// question finance asks when one fails.
    /// </remarks>
    public IReadOnlyCollection<RefundTicket> Tickets => _tickets;

    /// <summary>Adds a ticket to this refund.</summary>
    /// <param name="ticketId">The admission being refunded.</param>
    public void Include(Guid ticketId)
    {
        if (_tickets.Exists(t => t.TicketId == ticketId))
        {
            return;
        }

        _tickets.Add(new RefundTicket(ticketId));
    }

    private readonly List<RefundPayment> _payments = [];

    /// <summary>Which payments the money comes out of. Empty until the refund is first sent.</summary>
    /// <remarks>
    /// Usually one, the original sale. An exchange top-up is a second payment, and a provider
    /// returns no more on a payment than was taken on it. Stored before the provider is called, so
    /// a retry asks for exactly the same amounts.
    /// </remarks>
    public IReadOnlyCollection<RefundPayment> Payments => _payments;

    /// <summary>Takes part of this refund out of a payment.</summary>
    /// <param name="paymentId">The payment.</param>
    /// <param name="amount">How much of it. Must be positive.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result DrawFrom(Guid paymentId, decimal amount)
    {
        if (amount <= 0m
            || _payments.Sum(p => p.Amount) + amount > Amount
            || _payments.Exists(p => p.PaymentId == paymentId))
        {
            return Result.Failure(RefundErrors.AmountInvalid);
        }

        _payments.Add(new RefundPayment(paymentId, amount));

        return Result.Success();
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The order being refunded.</summary>
    public Guid OrderId { get; private set; }

    /// <summary>Why, for the audit trail and the buyer.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>
    /// What goes back to the buyer, after any policy fee. Taken from the frozen breakdown on
    /// each line, never from current prices (invariant 4).
    /// </summary>
    public decimal Amount { get; private set; }

    /// <summary>What the policy kept. Zero when the product charges no refund fee.</summary>
    public decimal Fee { get; private set; }

    /// <summary>ISO 4217 code, matching the order.</summary>
    public string Currency { get; private set; } = string.Empty;

    /// <summary>Who asked for it, for the audit entry.</summary>
    public string RequestedBy { get; private set; } = string.Empty;

    /// <summary>Where it is in its three steps.</summary>
    public RefundStatus Status { get; private set; }

    /// <summary>When it was recorded, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When the provider settled it, in UTC.</summary>
    public DateTimeOffset? SettledAt { get; private set; }

    /// <summary>The provider's reason for refusing, when it did.</summary>
    public string? FailureReason { get; private set; }

    /// <summary>Records a refund before the provider is called.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="orderId">The order. Must not be empty.</param>
    /// <param name="reason">Why. Required.</param>
    /// <param name="amount">What goes back. Must be greater than zero.</param>
    /// <param name="fee">What the policy keeps. Must not be negative.</param>
    /// <param name="currency">ISO 4217 code.</param>
    /// <param name="requestedBy">Who asked. Required.</param>
    /// <param name="createdAt">When it was recorded.</param>
    /// <returns>The refund, or a validation error.</returns>
    public static Result<Refund> Record(
        Guid organizationId,
        Guid orderId,
        string? reason,
        decimal amount,
        decimal fee,
        string currency,
        string? requestedBy,
        DateTimeOffset createdAt)
    {
        if (organizationId == Guid.Empty || orderId == Guid.Empty)
        {
            return Result<Refund>.Failure(RefundErrors.Incomplete);
        }

        if (string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(requestedBy))
        {
            return Result<Refund>.Failure(RefundErrors.ReasonRequired);
        }

        if (amount <= 0m)
        {
            // A refund of nothing is not a refund. Usually it means a fee swallowed the whole
            // line, which the caller should be told about rather than quietly recorded.
            return Result<Refund>.Failure(RefundErrors.AmountInvalid);
        }

        if (fee < 0m)
        {
            return Result<Refund>.Failure(RefundErrors.FeeInvalid);
        }

        return Result<Refund>.Success(new Refund(
            RoutedId.CreateBeside(orderId),
            organizationId,
            orderId,
            reason.Trim(),
            amount,
            fee,
            currency,
            requestedBy.Trim(),
            createdAt));
    }

    /// <summary>Records that the provider returned the money.</summary>
    /// <param name="settledAt">When it settled.</param>
    /// <returns>Success, or a state error.</returns>
    /// <remarks>Idempotent, because step 3 can be reached twice after a retry.</remarks>
    public Result Succeed(DateTimeOffset settledAt)
    {
        if (Status == RefundStatus.Succeeded)
        {
            return Result.Success();
        }

        if (Status != RefundStatus.Pending)
        {
            return Result.Failure(RefundErrors.InvalidState);
        }

        Status = RefundStatus.Succeeded;
        SettledAt = settledAt;
        FailureReason = null;

        return Result.Success();
    }

    /// <summary>Records that the provider refused.</summary>
    /// <param name="failureReason">What it said.</param>
    /// <returns>Success, or a state error.</returns>
    /// <remarks>
    /// The tickets stay invalid. Spec section 11 is explicit: money is owed, not tickets, so a
    /// failed refund goes to a finance queue rather than reinstating an admission somebody has
    /// already been told they no longer have.
    /// </remarks>
    public Result Fail(string? failureReason)
    {
        if (Status == RefundStatus.Succeeded)
        {
            return Result.Failure(RefundErrors.InvalidState);
        }

        Status = RefundStatus.Failed;
        FailureReason = string.IsNullOrWhiteSpace(failureReason)
            ? "The provider refused the refund."
            : failureReason.Trim();

        return Result.Success();
    }
}

/// <summary>One admission covered by a refund.</summary>
/// <param name="TicketId">The ticket refunded.</param>
public sealed record RefundTicket(Guid TicketId);

/// <summary>The part of a refund that comes out of one payment.</summary>
public sealed class RefundPayment
{
    internal RefundPayment(Guid paymentId, decimal amount)
    {
        PaymentId = paymentId;
        Amount = amount;
    }

    private RefundPayment()
    {
    }

    /// <summary>The payment.</summary>
    public Guid PaymentId { get; private set; }

    /// <summary>How much of the refund it covers.</summary>
    public decimal Amount { get; private set; }

    /// <summary>When the provider returned it, in UTC. Null until then.</summary>
    public DateTimeOffset? SettledAt { get; private set; }

    /// <summary>Records that the provider returned this part.</summary>
    /// <param name="settledAt">When.</param>
    public void Settle(DateTimeOffset settledAt) => SettledAt ??= settledAt;
}

/// <summary>Errors raised by refunds.</summary>
public static class RefundErrors
{
    /// <summary>A refund was recorded without its owning order or tenant.</summary>
    public static readonly Error Incomplete = new(
        "REFUND_INCOMPLETE",
        "A refund must belong to an organization and an order.");

    /// <summary>No reason, or no requester, was supplied.</summary>
    public static readonly Error ReasonRequired = new(
        "REFUND_REASON_REQUIRED",
        "A refund needs a reason and a requester.");

    /// <summary>The computed amount was zero or negative.</summary>
    public static readonly Error AmountInvalid = new(
        "REFUND_AMOUNT_INVALID",
        "A refund must return more than nothing.");

    /// <summary>The policy fee was negative.</summary>
    public static readonly Error FeeInvalid = new(
        "REFUND_FEE_INVALID",
        "A refund fee cannot be negative.");

    /// <summary>The refund is not in a state that allows the transition.</summary>
    public static readonly Error InvalidState = new(
        "REFUND_INVALID_STATE",
        "This refund can no longer change that way.");

    /// <summary>The slot is too close to its start for the product's policy.</summary>
    public static readonly Error CutoffPassed = new(
        "REFUND_CUTOFF_PASSED",
        "This product can no longer be refunded; its cutoff has passed.");

    /// <summary>The caller's role caps refunds below this amount.</summary>
    public static readonly Error ExceedsAuthority = new(
        "REFUND_EXCEEDS_AUTHORITY",
        "This refund is larger than your role may approve.");

    /// <summary>The named tickets are not all on the named order.</summary>
    public static readonly Error TicketsNotOnOrder = new(
        "REFUND_TICKETS_NOT_ON_ORDER",
        "Every ticket in a refund must belong to the order being refunded.");

    /// <summary>The tickets are being taken back in other databases.</summary>
    public static readonly Error InProgress = new(
        "REFUND_IN_PROGRESS",
        "A refund of this order is still being finished. Look at the order again in a minute.");

    /// <summary>The request named no tickets.</summary>
    public static readonly Error NoTickets = new(
        "REFUND_NO_TICKETS",
        "A refund must name at least one ticket.");

    /// <summary>No such refund.</summary>
    public static readonly Error NotFound = new(
        "REFUND_NOT_FOUND",
        "No such refund.");
}
