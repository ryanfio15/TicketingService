using Shouldly;
using Ticketing.Domain.Catalog;

namespace Ticketing.UnitTests.Catalog;

/// <summary>
/// The cancellation record's own rules (docs/design/phase1.md section 11). Its whole job is to be
/// a progress figure an operator can read while the worker chews through thousands of refunds, so
/// the accumulation and the end state are tested directly.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SlotCancellationTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid SlotId = Guid.CreateVersion7();
    private static readonly DateTimeOffset At = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Request_WithAReason_StartsPendingWithNothingDone()
    {
        var result = Request(ticketCount: 240);

        result.IsSuccess.ShouldBeTrue();

        var cancellation = result.Value;
        cancellation.Status.ShouldBe(SlotCancellationStatus.Pending);
        cancellation.TicketCount.ShouldBe(240);
        cancellation.VoidedCount.ShouldBe(0);
        cancellation.RefundedOrderCount.ShouldBe(0);
        cancellation.FailedRefundCount.ShouldBe(0);
        cancellation.CompletedAt.ShouldBeNull();
    }

    [Fact]
    public void Request_WithoutAReason_IsRefused()
    {
        // The reason reaches the buyers and the channels that sold to them, so a blank one is a
        // cancellation nobody can explain.
        var result = SlotCancellation.Request(Org, SlotId, "   ", "admin@venue", 10, At);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.CancellationReasonRequired);
    }

    [Fact]
    public void Request_WithoutARequester_IsRefused()
    {
        var result = SlotCancellation.Request(Org, SlotId, "Storm damage", null, 10, At);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(SlotErrors.CancellationReasonRequired);
    }

    [Fact]
    public void RecordBatch_AccumulatesAcrossPasses()
    {
        // Spec section 11 works in batches of 100, so the counts have to add up over many passes
        // rather than be set once.
        var cancellation = Request(ticketCount: 250).Value;

        cancellation.RecordBatch(100, 40, 1).IsSuccess.ShouldBeTrue();
        cancellation.RecordBatch(100, 38, 0).IsSuccess.ShouldBeTrue();
        cancellation.RecordBatch(50, 19, 2).IsSuccess.ShouldBeTrue();

        cancellation.Status.ShouldBe(SlotCancellationStatus.InProgress);
        cancellation.VoidedCount.ShouldBe(250);
        cancellation.RefundedOrderCount.ShouldBe(97);
        cancellation.FailedRefundCount.ShouldBe(3);
    }

    [Fact]
    public void RecordBatch_AfterCompletion_IsRefused()
    {
        var cancellation = Request(ticketCount: 1).Value;

        cancellation.RecordBatch(1, 1, 0);
        cancellation.Complete(At.AddMinutes(5));

        var again = cancellation.RecordBatch(1, 1, 0);

        again.IsFailure.ShouldBeTrue();
        again.Error.ShouldBe(SlotErrors.CancellationFinished);
        cancellation.VoidedCount.ShouldBe(1, "a finished clean-up does not keep counting");
    }

    [Fact]
    public void Complete_Twice_KeepsTheFirstFinishTime()
    {
        // The last batch can be retried after a crash, so completing again must be a no-op rather
        // than a moving finish time.
        var cancellation = Request(ticketCount: 1).Value;
        var finished = At.AddMinutes(5);

        cancellation.Complete(finished).IsSuccess.ShouldBeTrue();
        cancellation.Complete(At.AddHours(3)).IsSuccess.ShouldBeTrue();

        cancellation.CompletedAt.ShouldBe(finished);
    }

    [Fact]
    public void Complete_WithFailedRefundsOutstanding_StillFinishes()
    {
        // Spec section 11: the tickets stay invalid because money is owed, not tickets. Money
        // owed is a finance queue, not a reason to keep reprocessing dead admissions.
        var cancellation = Request(ticketCount: 2).Value;

        cancellation.RecordBatch(2, 1, 1);
        cancellation.Complete(At.AddMinutes(1));

        cancellation.Status.ShouldBe(SlotCancellationStatus.Completed);
        cancellation.FailedRefundCount.ShouldBe(1);
    }

    [Fact]
    public void AddLateTickets_AfterCompletion_StartsAgain()
    {
        var cancellation = Request(ticketCount: 1).Value;
        cancellation.RecordBatch(1, 1, 0);
        cancellation.Complete(At.AddMinutes(1));

        cancellation.AddLateTickets(2).IsSuccess.ShouldBeTrue();

        cancellation.TicketCount.ShouldBe(3);
        cancellation.Status.ShouldBe(SlotCancellationStatus.InProgress);
        cancellation.CompletedAt.ShouldBeNull();
        cancellation.RecordBatch(2, 1, 0).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void RecordRefund_AfterCompletion_StillCounts()
    {
        var cancellation = Request(ticketCount: 1).Value;
        cancellation.Complete(At.AddMinutes(1));

        cancellation.RecordRefund(succeeded: true);
        cancellation.RecordRefund(succeeded: false);

        (cancellation.RefundedOrderCount, cancellation.FailedRefundCount).ShouldBe((1, 1));
        cancellation.Status.ShouldBe(SlotCancellationStatus.Completed);
    }

    [Fact]
    public void AddLateTickets_OfNone_IsRefused() =>
        Request(ticketCount: 1).Value.AddLateTickets(0).Error.ShouldBe(SlotErrors.CancellationIncomplete);

    private static Ticketing.Domain.Common.Result<SlotCancellation> Request(int ticketCount) =>
        SlotCancellation.Request(Org, SlotId, "Storm damage", "admin@venue", ticketCount, At);
}
