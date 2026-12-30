using Shouldly;
using Ticketing.Application.Sharding;
using Ticketing.Application.Sharding.Planning;

namespace Ticketing.UnitTests.Sharding;

[Trait("Category", "Unit")]
public class ShardPlannerTests
{
    private static readonly DateTimeOffset Now = new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

    // Every shard carries 100 orders/s, so it is full at 70 and quiet under 30.
    private static readonly PlannedShard Control = new("control", ShardState.Active, 100, CanBeEmptied: false);

    private static readonly PlannedShard One = new("pool1", ShardState.Active, 100);

    private static readonly PlannedShard Two = new("pool2", ShardState.Active, 100);

    private static readonly PlannedShard Spare = new("spare", ShardState.Ready, 100);

    private readonly PlannerOptions _options = new();

    [Fact]
    public void Decide_WhenNothingOpensAndASpareIsReady_DoesNothing() =>
        Decide([Control, One, Spare], [Opening(2, One, hours: 5, orders: 60)]).ShouldBeEmpty();

    [Fact]
    public void Decide_WithoutASpare_AddsOneOnlyOnce()
    {
        Decide([Control], []).Single().Action.ShouldBe(ShardAction.Add);
        Decide([Control, Spare with { State = ShardState.Provisioning }], []).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(23, true)]
    [InlineData(25, false)]
    public void Decide_WhenSalesOpenThatDoNotFit_AddsShardsADayAhead(int hours, bool adds)
    {
        // Together 200 orders/s, and three shards at 70% are needed for that.
        var decisions = Decide(
            [Control, One, Spare],
            [.. Enumerable.Range(2, 4).Select(slice => Opening(slice, slice % 2 == 0 ? One : Control, hours, 50))]);

        decisions.Any(d => d.Action == ShardAction.Activate && d.Shard == "spare").ShouldBe(adds);
    }

    [Fact]
    public void Decide_WhenSalesOpenAtDifferentTimes_DoesNotAddThemUp() =>
        Decide(
            [Control, One, Spare],
            [Opening(2, One, 3, 60), Opening(3, One, 6, 60), Opening(4, Control, 9, 60), Opening(5, One, 12, 60)])
            .ShouldBeEmpty();

    [Fact]
    public void Decide_WhenFarMoreIsExpected_AddsSeveralButNotMoreThanAllowed()
    {
        _options.MaxShards = 5;

        var decisions = Decide([Control], [.. Enumerable.Range(2, 20).Select(s => Opening(s, Control, 10, 50))]);

        decisions.Count(d => d.Action == ShardAction.Add).ShouldBe(4);
        decisions.ShouldContain(d => d.Action == ShardAction.Warn && d.Reason.Contains("no more than 5"));
    }

    [Fact]
    public void Decide_WhenCapacityIsMissing_TakesBackAShardThatIsBeingEmptiedFirst()
    {
        var decisions = Decide(
            [Control, One with { State = ShardState.Draining }, Spare],
            [Opening(2, Control, 5, 60), Opening(3, Control, 5, 60)]);

        decisions[0].ShouldBe(new ShardDecision(ShardAction.Resume, decisions[0].Reason, "pool1"));
        decisions.ShouldNotContain(d => d.Action == ShardAction.Activate);
    }

    [Fact]
    public void Decide_WhenTwoSalesOpenTogetherOnOneShard_MovesTheSmallestThatIsEnough()
    {
        var decision = Decide(
            [Control, One, Spare],
            [Opening(2, One, 5, 50), Opening(3, One, 5, 30), Opening(4, One, 5, 5), Opening(5, One, 9, 1)])
            .Single();

        decision.Action.ShouldBe(ShardAction.Move);
        decision.Slice.ShouldBe(3);
        decision.Shard.ShouldBe("control");
    }

    [Fact]
    public void Decide_WhenTheRushIsOnAlready_LeavesTheBusiestWhereItIs()
    {
        var decision = Decide(
            [Control, One, Spare],
            [Selling(2, One, 60), Selling(3, One, 25), Selling(4, One, 0)]).Single();

        decision.Slice.ShouldBe(3);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(-30)]
    public void Decide_NearASalesOpening_MovesNothing(int minutes)
    {
        var decisions = Decide(
            [Control, One, Spare],
            [
                Opening(2, One, 5, 50), Opening(3, One, 5, 30),
                new PlannedEvent(4, "control", [new PlannedOpening(Now.AddMinutes(minutes), 1)]),
            ]);

        decisions.ShouldNotContain(d => d.Action == ShardAction.Move);
    }

    [Fact]
    public void Decide_WhileAnotherMoveUsesTheShard_WaitsForIt() =>
        Decide(
            [Control, One with { IsInAMove = true }, Spare],
            [Opening(2, One, 5, 50), Opening(3, One, 5, 30)])
            .ShouldNotContain(d => d.Action == ShardAction.Move);

    [Fact]
    public void Decide_ForAnEventThatJustMoved_LeavesItWhereItIs() =>
        Decide(
            [Control, One, Spare],
            [
                Opening(2, One, 5, 50) with { LastMovedAt = Now.AddMinutes(-20) },
                Opening(3, One, 5, 30) with { LastMovedAt = Now.AddMinutes(-20) },
            ])
            .ShouldNotContain(d => d.Action == ShardAction.Move);

    [Fact]
    public void Decide_WhenNoShardHasRoomForAnEvent_AddsOne()
    {
        // 130 in all, which two shards can carry, but no shard has room for another 30.
        var decisions = Decide(
            [Control, One, Spare],
            [Opening(2, One, 5, 45), Opening(3, One, 5, 30), Opening(4, Control, 5, 55)]);

        decisions.Single().ShouldBe(new ShardDecision(ShardAction.Activate, decisions[0].Reason, "spare"));
    }

    [Fact]
    public void Decide_ForEventsThatNoShardCanCarry_WarnsInsteadOfAddingForever()
    {
        _options.MaxShards = 100;
        var shards = Enumerable.Range(1, 6).Select(n => One with { Name = $"pool{n}" }).Append(Spare).ToList();

        var decisions = Decide(shards, [Opening(2, One, 5, 150), Opening(3, One, 5, 150)]);

        decisions.Single().Action.ShouldBe(ShardAction.Warn);
        decisions.Single().Shard.ShouldBe("pool1");
    }

    [Fact]
    public void Decide_WhenAShardWasQuietForADay_EmptiesItOneEventAtATime()
    {
        var quiet = One with { QuietSince = Now.AddHours(-25) };
        PlannedEvent[] events = [Selling(2, One, 1), Selling(3, One, 1), Selling(4, Two, 20)];

        var decisions = Decide([Control, quiet, Two, Spare], events);

        decisions.Select(d => d.Action).ShouldBe([ShardAction.Drain, ShardAction.Move]);
        decisions[1].Slice.ShouldBe(2);
        decisions[1].Shard.ShouldBe("control");
    }

    [Fact]
    public void Decide_WhenEmptyingWouldBeTooEarlyOrTooMuch_KeepsTheShard()
    {
        var quiet = One with { QuietSince = Now.AddHours(-25) };

        // Quiet for less than a day.
        Decide([Control, One with { QuietSince = Now.AddHours(-23) }, Spare], []).ShouldBeEmpty();

        // The fewest there may be.
        _options.MinShards = 2;
        Decide([Control, quiet, Spare], []).ShouldBeEmpty();
        _options.MinShards = 1;

        // The other one could not do what opens in six days.
        Decide([Control, quiet, Spare], [Opening(2, One, hours: 6 * 24, orders: 65)]).ShouldBeEmpty();

        // The control database, and shards somebody listed by hand.
        Decide([quiet with { CanBeEmptied = false }, Two, Spare], []).ShouldBeEmpty();

        // One at a time.
        Decide([Control, quiet, Two with { State = ShardState.Draining }, Spare], []).ShouldBeEmpty();
    }

    [Fact]
    public void Decide_ForTheFirstSlice_NeverMovesIt()
    {
        // It would be the smallest that is enough.
        var decisions = Decide(
            [Control, One, Spare],
            [new PlannedEvent(1, "control", [new PlannedOpening(Now.AddHours(5), 30)]), Opening(2, Control, 5, 50)]);

        decisions.Single().Slice.ShouldBe(2);
    }

    [Fact]
    public void Estimate_FromStock_SellsOutInTenMinutes() =>
        new ShardPlanner(_options).Estimate(60_000).ShouldBe(50);

    private IReadOnlyList<ShardDecision> Decide(
        IReadOnlyList<PlannedShard> shards,
        IReadOnlyList<PlannedEvent> events) =>
        new ShardPlanner(_options).Decide(shards, events, Now);

    private static PlannedEvent Opening(int slice, PlannedShard shard, int hours, double orders) =>
        new(slice, shard.Name, [new PlannedOpening(Now.AddHours(hours), orders)]);

    private static PlannedEvent Selling(int slice, PlannedShard shard, double orders) =>
        new(slice, shard.Name, [], orders);
}
