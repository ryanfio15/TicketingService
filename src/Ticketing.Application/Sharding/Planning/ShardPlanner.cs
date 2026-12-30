namespace Ticketing.Application.Sharding.Planning;

/// <summary>
/// Decides when shards are added, emptied and evened out (docs/design/phase2-scale-out.md section 5).
/// </summary>
/// <param name="options">The limits.</param>
/// <remarks>
/// It only decides. A decision that is not carried out is made again the next time, because nothing is
/// remembered here.
/// </remarks>
public sealed class ShardPlanner(PlannerOptions options)
{
    // The first slice holds everything from before there were shards, and cannot move.
    private const int CannotMove = 1;

    private TimeSpan Rush => TimeSpan.FromMinutes(options.RushMinutes);

    private TimeSpan KeepStill => TimeSpan.FromMinutes(options.KeepStillMinutes);

    /// <summary>Estimates the rush for an event from its stock.</summary>
    /// <param name="capacity">How many tickets go on sale together.</param>
    /// <returns>Orders per second.</returns>
    public double Estimate(long capacity) =>
        capacity / (double)options.TicketsPerOrder / (options.SellOutMinutes * 60);

    /// <summary>The highest load that events are expected to make together.</summary>
    /// <param name="events">The events.</param>
    /// <param name="now">The current instant.</param>
    /// <param name="ahead">How far to look ahead.</param>
    /// <returns>Orders per second, and when.</returns>
    public (double OrdersPerSecond, DateTimeOffset At) FindPeak(
        IEnumerable<PlannedEvent> events,
        DateTimeOffset now,
        TimeSpan ahead)
    {
        var all = events.ToList();

        // Load only rises when sales open, so no other moment can be the highest.
        return all
            .SelectMany(e => e.Openings)
            .Select(opening => opening.At)
            .Where(at => at > now && at <= now + ahead)
            .Append(now)
            .Distinct()
            .Order()
            .Select(at => (Load: all.Sum(e => LoadAt(e, at)), At: at))
            .MaxBy(moment => moment.Load);
    }

    /// <summary>Whether no sales open on a shard around now, so that an event may move to or from it.</summary>
    /// <param name="events">The events on it.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>True when one may move.</returns>
    public bool IsStill(IEnumerable<PlannedEvent> events, DateTimeOffset now) =>
        !events.SelectMany(e => e.Openings).Any(opening => (opening.At - now).Duration() < KeepStill);

    /// <summary>Whether a shard has little to do.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="events">The events on it.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>True when it has.</returns>
    public bool IsQuiet(PlannedShard shard, IEnumerable<PlannedEvent> events, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(shard);

        return events.Sum(e => LoadAt(e, now)) < Share(shard, options.QuietPercent);
    }

    /// <summary>Decides what to do now.</summary>
    /// <param name="shards">Every shard that is not archived or removed.</param>
    /// <param name="events">Every slice.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>What to do, in order.</returns>
    public IReadOnlyList<ShardDecision> Decide(
        IReadOnlyList<PlannedShard> shards,
        IReadOnlyList<PlannedEvent> events,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(shards);
        ArgumentNullException.ThrowIfNull(events);

        var decisions = new List<ShardDecision>();
        var board = new Board(shards, events);

        var cramped = Balance(board, now, decisions);
        var isShort = AddCapacity(board, now, cramped, decisions);

        if (!isShort)
        {
            StartDraining(board, now, decisions);
        }

        ContinueDraining(board, now, decisions);

        return decisions;
    }

    /// <summary>Moves events away from shards that will have too many orders.</summary>
    /// <returns>Whether an event has to move and there is no room for it.</returns>
    private bool Balance(Board board, DateTimeOffset now, List<ShardDecision> decisions)
    {
        var cramped = false;
        var ahead = TimeSpan.FromHours(options.LookAheadHours);

        foreach (var shard in board.In(ShardState.Active))
        {
            var here = board.On(shard);
            var (peak, at) = FindPeak(here, now, ahead);
            var excess = peak - Share(shard, options.FullPercent);

            if (excess <= 0)
            {
                continue;
            }

            // The busiest one stays when the rush is on already: moving it would only add to the work.
            var busiest = here.MaxBy(e => LoadAt(e, at));
            var movable = here
                .Where(e => e.Slice != CannotMove && !e.IsMoving && LoadAt(e, at) > 0)
                .Where(e => at > now || e != busiest)
                .Where(e => e.LastMovedAt is not { } moved
                    || now - moved >= TimeSpan.FromMinutes(options.MoveAgainAfterMinutes))
                .ToList();

            // An event that no shard can carry gains nothing from another one. It has to be split.
            var fitting = movable.Where(e => LoadAt(e, at) <= board.In(ShardState.Active)
                .Max(any => Share(any, options.FullPercent))).ToList();

            if (fitting.Count == 0 || here.Count(e => LoadAt(e, at) > 0) == 1)
            {
                if (!here.Any(e => e.IsMoving))
                {
                    decisions.Add(new ShardDecision(
                        ShardAction.Warn,
                        $"It is expected to get {peak:0} orders/s at {at:u}, and no event can move away now.",
                        shard.Name));
                }

                continue;
            }

            // The smallest one that is enough, or else the largest.
            var candidates = fitting
                .OrderBy(e => LoadAt(e, at) >= excess ? 0 : 1)
                .ThenBy(e => LoadAt(e, at) >= excess ? LoadAt(e, at) : -LoadAt(e, at))
                .Select(e => (Event: e, Target: FindRoom(board, shard, e, now)))
                .ToList();

            if (candidates.All(candidate => candidate.Target is null))
            {
                cramped = true;

                continue;
            }

            if (shard.IsInAMove || !IsStill(here, now))
            {
                continue;
            }

            var (chosen, target) = candidates.FirstOrDefault(
                candidate => candidate.Target is { IsInAMove: false } room && IsStill(board.On(room), now));

            if (target is not null)
            {
                decisions.Add(board.Move(
                    chosen, target, $"{shard.Name} is expected to get {peak:0} orders/s at {at:u}."));
            }
        }

        return cramped;
    }

    private bool AddCapacity(Board board, DateTimeOffset now, bool cramped, List<ShardDecision> decisions)
    {
        var (peak, at) = FindPeak(board.Events, now, TimeSpan.FromHours(options.LookAheadHours));
        var missing = peak - board.In(ShardState.Active).Sum(shard => Share(shard, options.FullPercent));
        var isShort = cramped || missing > 0;
        var reason = missing > 0
            ? $"{peak:0} orders/s are expected at {at:u}."
            : "An event has to move, and no shard has room for it.";

        if (isShort)
        {
            // The quickest first.
            var waiting = board.In(ShardState.Draining).Concat(board.In(ShardState.Empty))
                .Select(shard => (shard, ShardAction.Resume))
                .Concat(board.In(ShardState.Ready).Select(shard => (shard, ShardAction.Activate)));
            var needsOne = cramped;

            foreach (var (shard, action) in waiting)
            {
                if (missing <= 0 && !needsOne)
                {
                    break;
                }

                decisions.Add(new ShardDecision(action, reason, shard.Name));
                board.Change(shard, ShardState.Active);
                missing -= Share(shard, options.FullPercent);
                needsOne = false;
            }

            foreach (var coming in board.In(ShardState.Provisioning))
            {
                missing -= Share(coming, options.FullPercent);
                needsOne = false;
            }

            // Those that are created become active in a later pass, when they are ready.
            while (missing > 0 || needsOne)
            {
                if (!TryAdd(board, reason, decisions))
                {
                    return true;
                }

                missing -= Share(board.Shards[^1], options.FullPercent);
                needsOne = false;
            }
        }

        var spare = board.In(ShardState.Ready).Count + board.In(ShardState.Provisioning).Count;

        if (!isShort && spare < options.SpareShards && board.Shards.Count < options.MaxShards)
        {
            TryAdd(board, $"{options.SpareShards} should be ready for a rush.", decisions);
        }

        return isShort;
    }

    private bool TryAdd(Board board, string reason, List<ShardDecision> decisions)
    {
        if (board.Shards.Count >= options.MaxShards)
        {
            decisions.Add(new ShardDecision(
                ShardAction.Warn, $"{reason} There may be no more than {options.MaxShards} shards."));

            return false;
        }

        decisions.Add(new ShardDecision(ShardAction.Add, reason));
        board.Shards.Add(new PlannedShard(
            string.Empty, ShardState.Provisioning, board.Shards.Max(shard => shard.RatedOrdersPerSecond)));

        return true;
    }

    private void StartDraining(Board board, DateTimeOffset now, List<ShardDecision> decisions)
    {
        var active = board.In(ShardState.Active);

        if (active.Count <= options.MinShards || board.In(ShardState.Draining).Count > 0)
        {
            return;
        }

        var (peak, _) = FindPeak(board.Events, now, TimeSpan.FromDays(options.CarryDays));

        var chosen = active
            .Where(shard => shard.CanBeEmptied && !shard.IsInAMove
                && shard.QuietSince is { } since && now - since >= TimeSpan.FromMinutes(options.QuietMinutes))
            .Where(shard => peak < active.Where(other => other != shard)
                .Sum(other => Share(other, options.CarryPercent)))
            .MinBy(shard => board.On(shard).Count);

        if (chosen is not null)
        {
            decisions.Add(new ShardDecision(
                ShardAction.Drain,
                $"It has had little to do since {chosen.QuietSince:u}, and the others can do it all.",
                chosen.Name));
            board.Change(chosen, ShardState.Draining);
        }
    }

    private void ContinueDraining(Board board, DateTimeOffset now, List<ShardDecision> decisions)
    {
        foreach (var shard in board.In(ShardState.Draining).Where(shard => !shard.IsInAMove))
        {
            var here = board.On(shard);

            if (!IsStill(here, now))
            {
                continue;
            }

            foreach (var e in here.Where(e => e.Slice != CannotMove && !e.IsMoving).OrderBy(e => e.Slice))
            {
                if (FindRoom(board, shard, e, now, mustBeStill: true) is { } target)
                {
                    decisions.Add(board.Move(e, target, $"{shard.Name} is being emptied."));

                    break;
                }
            }
        }
    }

    /// <summary>Finds the active shard with the most room left after taking an event.</summary>
    private PlannedShard? FindRoom(
        Board board,
        PlannedShard from,
        PlannedEvent moving,
        DateTimeOffset now,
        bool mustBeStill = false) =>
        board.In(ShardState.Active)
            .Where(shard => shard.Name != from.Name)
            .Where(shard => !mustBeStill || (!shard.IsInAMove && IsStill(board.On(shard), now)))
            .Select(shard => (Shard: shard, Load: FindPeak(
                board.On(shard).Append(moving), now, TimeSpan.FromHours(options.LookAheadHours)).OrdersPerSecond))
            .Where(room => room.Load <= Share(room.Shard, options.FullPercent))
            .OrderBy(room => room.Load / room.Shard.RatedOrdersPerSecond)
            .ThenBy(room => board.On(room.Shard).Count)
            .Select(room => room.Shard)
            .FirstOrDefault();

    private double LoadAt(PlannedEvent e, DateTimeOffset at) =>
        Math.Max(
            e.MeasuredOrdersPerSecond,
            e.Openings.Where(opening => opening.At <= at && at < opening.At + Rush)
                .Sum(opening => opening.OrdersPerSecond));

    private static double Share(PlannedShard shard, int percent) =>
        shard.RatedOrdersPerSecond * (percent / 100.0);

    /// <summary>The situation, as it will be once the decisions made so far are carried out.</summary>
    private sealed class Board(IEnumerable<PlannedShard> shards, IEnumerable<PlannedEvent> events)
    {
        public List<PlannedShard> Shards { get; } = [.. shards];

        public List<PlannedEvent> Events { get; } = [.. events];

        public IReadOnlyList<PlannedShard> In(ShardState state) => [.. Shards.Where(shard => shard.State == state)];

        public IReadOnlyList<PlannedEvent> On(PlannedShard shard) =>
            [.. Events.Where(e => e.Shard == shard.Name)];

        public void Change(PlannedShard shard, ShardState state) =>
            Shards[Shards.IndexOf(shard)] = shard with { State = state };

        public ShardDecision Move(PlannedEvent e, PlannedShard target, string reason)
        {
            foreach (var name in new[] { e.Shard, target.Name })
            {
                var index = Shards.FindIndex(shard => shard.Name == name);
                Shards[index] = Shards[index] with { IsInAMove = true };
            }

            Events[Events.IndexOf(e)] = e with { Shard = target.Name, IsMoving = true };

            return new ShardDecision(ShardAction.Move, reason, target.Name, e.Slice);
        }
    }
}
