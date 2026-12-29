using Ticketing.Domain.Common;

namespace Ticketing.Domain.Catalog;

/// <summary>How far a slot cancellation has got (docs/design/phase1.md section 11).</summary>
public enum SlotCancellationStatus
{
    /// <summary>Requested. The worker has not started yet.</summary>
    Pending = 1,

    /// <summary>Part way through voiding tickets and refunding orders.</summary>
    InProgress = 2,

    /// <summary>Every ticket voided and every order refunded.</summary>
    Completed = 3,
}

/// <summary>
/// A cancelled slot's clean-up, and how far it has got (docs/design/phase1.md section 11).
/// </summary>
/// <remarks>
/// <para>
/// Spec section 11 makes this the bulk case: the worker voids every ticket and refunds every
/// order "in batches of 100", and "progress can be read back through the admin API". That
/// sentence is why this type exists — progress that is only in a log is not progress anybody can
/// read, and an operator who has just cancelled a sold-out show will ask how far it has got.
/// </para>
/// <para>
/// The request and the work are deliberately separate. Cancelling a slot with two thousand
/// tickets inside one request would hold a transaction across thousands of refunds, any one of
/// which can fail at the provider; the slot is marked cancelled immediately so nothing else
/// sells, and the money follows in batches that can each be retried.
/// </para>
/// </remarks>
public sealed class SlotCancellation : AggregateRoot
{
    private SlotCancellation(
        Guid id,
        Guid organizationId,
        Guid slotId,
        string reason,
        string requestedBy,
        int ticketCount,
        DateTimeOffset requestedAt) : base(id)
    {
        OrganizationId = organizationId;
        SlotId = slotId;
        Reason = reason;
        RequestedBy = requestedBy;
        TicketCount = ticketCount;
        RequestedAt = requestedAt;
        Status = SlotCancellationStatus.Pending;
    }

    private SlotCancellation()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The slot being cancelled.</summary>
    public Guid SlotId { get; private set; }

    /// <summary>Why, for the audit trail and the buyers.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>Who cancelled it.</summary>
    public string RequestedBy { get; private set; } = string.Empty;

    /// <summary>How many admissions existed when it was cancelled.</summary>
    public int TicketCount { get; private set; }

    /// <summary>How many have been voided so far.</summary>
    public int VoidedCount { get; private set; }

    /// <summary>How many orders have been refunded so far.</summary>
    public int RefundedOrderCount { get; private set; }

    /// <summary>How many refunds the provider refused, and finance must chase.</summary>
    public int FailedRefundCount { get; private set; }

    /// <summary>Where the clean-up has got to.</summary>
    public SlotCancellationStatus Status { get; private set; }

    /// <summary>When it was requested, in UTC.</summary>
    public DateTimeOffset RequestedAt { get; private set; }

    /// <summary>When the clean-up finished, in UTC.</summary>
    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>Records a cancellation for the worker to act on.</summary>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="slotId">The slot.</param>
    /// <param name="reason">Why. Required.</param>
    /// <param name="requestedBy">Who asked. Required.</param>
    /// <param name="ticketCount">How many admissions exist.</param>
    /// <param name="requestedAt">When.</param>
    /// <returns>The cancellation, or a validation error.</returns>
    public static Result<SlotCancellation> Request(
        Guid organizationId,
        Guid slotId,
        string? reason,
        string? requestedBy,
        int ticketCount,
        DateTimeOffset requestedAt)
    {
        if (organizationId == Guid.Empty || slotId == Guid.Empty)
        {
            return Result<SlotCancellation>.Failure(SlotErrors.CancellationIncomplete);
        }

        if (string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(requestedBy))
        {
            return Result<SlotCancellation>.Failure(SlotErrors.CancellationReasonRequired);
        }

        if (ticketCount < 0)
        {
            return Result<SlotCancellation>.Failure(SlotErrors.CancellationIncomplete);
        }

        return Result<SlotCancellation>.Success(new SlotCancellation(
            RoutedId.CreateBeside(slotId),
            organizationId,
            slotId,
            reason.Trim(),
            requestedBy.Trim(),
            ticketCount,
            requestedAt));
    }

    /// <summary>Records what one batch achieved.</summary>
    /// <param name="voided">Admissions voided in this batch.</param>
    /// <param name="refundedOrders">Orders refunded in this batch.</param>
    /// <param name="failedRefunds">Refunds the provider refused in this batch.</param>
    /// <returns>Success, or a state error when it is already finished.</returns>
    public Result RecordBatch(int voided, int refundedOrders, int failedRefunds)
    {
        if (Status == SlotCancellationStatus.Completed)
        {
            return Result.Failure(SlotErrors.CancellationFinished);
        }

        if (voided < 0 || refundedOrders < 0 || failedRefunds < 0)
        {
            return Result.Failure(SlotErrors.CancellationIncomplete);
        }

        Status = SlotCancellationStatus.InProgress;
        VoidedCount += voided;
        RefundedOrderCount += refundedOrders;
        FailedRefundCount += failedRefunds;

        return Result.Success();
    }

    /// <summary>Counts a refund made in another database.</summary>
    /// <param name="succeeded">Whether the money went back.</param>
    /// <remarks>
    /// Also counts after completion: the tickets are void by then, and that database may have been down.
    /// </remarks>
    public void RecordRefund(bool succeeded)
    {
        RefundedOrderCount += succeeded ? 1 : 0;
        FailedRefundCount += succeeded ? 0 : 1;
    }

    /// <summary>Adds tickets issued after the slot was cancelled, and starts again if it had finished.</summary>
    /// <param name="count">How many. Must be greater than zero.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// A buyer who was already paying gets tickets for a slot that no longer happens. They are voided and
    /// refunded like all the others.
    /// </remarks>
    public Result AddLateTickets(int count)
    {
        if (count <= 0)
        {
            return Result.Failure(SlotErrors.CancellationIncomplete);
        }

        TicketCount += count;

        if (Status == SlotCancellationStatus.Completed)
        {
            Status = SlotCancellationStatus.InProgress;
            CompletedAt = null;
        }

        return Result.Success();
    }

    /// <summary>Marks the clean-up finished.</summary>
    /// <param name="completedAt">When.</param>
    /// <returns>Success. Idempotent, because a final batch can be retried.</returns>
    /// <remarks>
    /// Completing with failed refunds outstanding is correct: the tickets really are void and the
    /// slot really is cancelled, and the money owed is finance's queue rather than a reason to
    /// keep reprocessing admissions that are already dead.
    /// </remarks>
    public Result Complete(DateTimeOffset completedAt)
    {
        if (Status == SlotCancellationStatus.Completed)
        {
            return Result.Success();
        }

        Status = SlotCancellationStatus.Completed;
        CompletedAt = completedAt;

        return Result.Success();
    }
}
