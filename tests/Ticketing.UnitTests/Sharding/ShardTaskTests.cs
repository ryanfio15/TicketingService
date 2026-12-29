using Ticketing.Domain.Common;
using Ticketing.Domain.Sharding;

namespace Ticketing.UnitTests.Sharding;

[Trait("Category", "Unit")]
public sealed class ShardTaskTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_ForAnOrder_LivesInTheOrdersSliceAndWaitsBeforeTheFirstRetry()
    {
        var orderId = RoutedId.Create(7);

        var task = ShardTask.Create(
            Guid.CreateVersion7(), orderId, RoutedId.Create(9), ShardTaskKind.Sell, "[]", Now,
            TimeSpan.FromSeconds(10)).Value;

        RoutedId.SliceOf(task.Id).ShouldBe(7);
        task.NextAttemptAt.ShouldBe(Now.AddSeconds(10));
        task.Outcome.ShouldBeNull();
    }

    [Fact]
    public void Create_ByAnEventForAnOrderElsewhere_LivesInTheEventsSlice()
    {
        var orderId = RoutedId.Create(7);

        var task = ShardTask.Create(
            Guid.CreateVersion7(), orderId, orderId, ShardTaskKind.RefundCancelled, "[]", Now, TimeSpan.Zero,
            sourceId: RoutedId.Create(9)).Value;

        RoutedId.SliceOf(task.Id).ShouldBe(9);
        task.TargetId.ShouldBe(orderId);
    }

    [Fact]
    public void Create_WithoutAPayload_IsRefused() =>
        ShardTask.Create(
                Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), ShardTaskKind.Sell, " ",
                Now, TimeSpan.Zero)
            .Error.ShouldBe(ShardTaskErrors.Incomplete);

    [Fact]
    public void Answer_Repeated_AcceptsOnlyTheSameAnswer()
    {
        var task = Waiting();

        task.Answer(ShardTaskOutcome.Done).IsSuccess.ShouldBeTrue();
        task.Answer(ShardTaskOutcome.Done).IsSuccess.ShouldBeTrue();
        task.Answer(ShardTaskOutcome.Refused).Error.ShouldBe(ShardTaskErrors.AlreadyAnswered);
        task.Outcome.ShouldBe(ShardTaskOutcome.Done);
    }

    [Fact]
    public void Retry_AgainAndAgain_WaitsLongerUpToAMinute()
    {
        var task = Waiting();
        var delays = new List<double>();

        for (var attempt = 0; attempt < 40; attempt++)
        {
            task.Retry("down", Now).IsSuccess.ShouldBeTrue();
            delays.Add((task.NextAttemptAt - Now).TotalSeconds);
        }

        delays.Take(6).ShouldBe([2, 4, 8, 16, 32, 60]);
        delays.Max().ShouldBe(60);
        task.LastError.ShouldBe("down");
    }

    [Fact]
    public void Complete_BeforeTheAnswer_IsRefused()
    {
        var task = Waiting();

        task.Complete(Now).Error.ShouldBe(ShardTaskErrors.NotAnswered);

        task.Answer(ShardTaskOutcome.Refused);
        task.Complete(Now).IsSuccess.ShouldBeTrue();
        task.CompletedAt.ShouldBe(Now);
        task.Retry("late", Now).Error.ShouldBe(ShardTaskErrors.AlreadyComplete);
    }

    private static ShardTask Waiting() => ShardTask.Create(
        Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), ShardTaskKind.Sell, "[]", Now,
        TimeSpan.Zero).Value;
}
