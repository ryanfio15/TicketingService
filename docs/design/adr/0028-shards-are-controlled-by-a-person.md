# 0028. Shards are controlled by a person, not by a program

- Status: accepted
- Date: 2026-12-30
- Deciders: maintainer
- Supersedes: [ADR 0026](0026-the-controller-decides-from-the-sales-calendar.md)

## Context

[ADR 0026](0026-the-controller-decides-from-the-sales-calendar.md) gave `Ticketing.Controller` the decision: it read the
sales calendar, worked out what each database would be asked to do, and then added databases, evened them out and
emptied quiet ones by itself. It worked — on FABRIC it started three SQL Servers and spread twelve events over them
while they sold, losing no order and overselling nothing (`tests/load/README.md`).

Two things about it were then weighed again.

**The ratio between how often it decides and what a wrong decision costs is bad.** Moves happen days apart, and each one
freezes an event for 1.7 to 4.4 seconds — real buyers, mid-checkout. There may be at most eight databases
(`MaxShards`). Automation earns its keep when decisions are frequent and a wrong one is cheap; here it is the other way
round, and eight databases against a sales calendar is something a person can hold in their head.

**The stuck drain showed the shape of the risk.** Emptying a database got stuck because the comparison inside the pause
was too slow on a target holding 300,000 orders. The controller asked for the same move again every pass: eleven
failures in eighty minutes, each one making that event's buyers wait, until somebody stopped it by hand. The mover's
defect is fixed ([ADR 0024](0024-moving-an-event-between-databases.md)), but the controller's part was not that defect.
`ShardPlanner` is a pure function of the facts it is given, and failure history was not one of them, so it had no way to
notice that what it was doing was not working. A loop that can act but cannot tell that acting is failing is the
problem, and backoff only makes it slower.

## Decision

1. **The deciding goes; the doing stays.** `ShardController` and `ShardPlanner`, with its `Planned*` and
   `ShardDecision` types, are deleted. `ShardLifecycle`, `SliceMover` and the per-database SQL Servers of
   [ADR 0027](0027-one-sql-server-per-shard-on-kubernetes.md) stay exactly as they are. Nothing about routing, slice
   ownership, cross-database orders or the mover changes.
2. **The privileged program stays, renamed and stripped.** `Ticketing.Controller` becomes `Ticketing.ShardOps`: the
   same host, the same Kubernetes ServiceAccount and the same administrator login, with the planner taken out. It was
   never only the deciding that justified a separate process —
   [ADR 0024](0024-moving-an-event-between-databases.md) says the mover needs `ALTER` on the tables, which the API and
   the worker must not have, and ADR 0027 adds the right to create and delete SQL Servers. Folding this into the worker
   would have given the process that takes payments and issues tickets the power to drop a database. So the loop that
   *carries out* the work keeps its own identity; only the loop that *chose* the work is gone.
3. **A person asks, through its command line.** `list`, `add`, `drain`, `resume`, `move` and `approve-removal` on
   `Ticketing.ShardOps`. `list`, `approve-removal` and the lifecycle methods behind them already existed for an
   operator; the rest is the same `ShardLifecycle` and `SliceMover` surface, which was always written for a caller who
   had already decided. With no command it runs the loop that carries out what is due.
4. **The load figures stay, and are shown to the operator.** `ShardLoadReader` measures orders per second per event and
   reads the openings that are coming. A person deciding by hand needs exactly the facts the planner used to eat.
   `Product.ExpectedOrdersPerSecond` stays for the same reason.

## Consequences

- **Nothing reacts out of hours.** A sale that opens at 3am on a database with no room now needs somebody to have added
  one beforehand. This is the real cost, and it is accepted: the sales calendar is known days ahead, so the decision
  does not have to be fast, only remembered.
- **The predictive idea is kept, as advice rather than action.** Deciding from the sales calendar instead of from CPU is
  still the right way to size this system — ticketing load is a step function at a known instant, and anything reactive
  is late by definition. What changes is who acts on it.
- `PlannerOptions` becomes `ShardLoadOptions` with only what the reader needs (`MeasureMinutes`, `RushMinutes`,
  `CarryDays`, `SellOutMinutes`, `TicketsPerOrder`), and `ShardPlanner.Estimate` — capacity to orders per second — moves
  onto it, because estimating the rush of an event that declares nothing is still wanted for the figures shown.
  `KeepStillMinutes` goes with the planner: it said when a move was allowed, which is now a person's judgement.
- `PlannedOpening` becomes `SalesOpening`, as nothing plans any more.
- **Nothing stops an operator moving an event while its sales are opening.** `KeepStillMinutes` used to refuse that.
  The mover still undoes a move whose pause would be too long, so the failure is safe rather than silent, but the
  judgement the planner made is now the operator's and the command line does not second-guess it. If that proves to be
  the wrong trade, the check belongs in `SliceMover.RequestAsync`, where the CLI and anything later both pass through.
- The step 5 load test keeps its findings. What it proved about the *mover* under load — the hold-expiry sweep locking
  many events, change tracking on idempotency records, moves slowing every order — is unchanged and still true. What it
  proved about the controller deciding well is no longer about anything in the tree.
- **Going back is cheap.** The planner was a pure function and is in the history; the admin API and the worker job it
  would need already exist after this change. If eight databases ever become eighty, the decision can be automated again
  on top of the same machinery, with the dry-run mode and the budget of moves it should have had.

## Alternatives

- **Keep the controller and add a dry-run mode and a daily budget of moves.** The two things it was missing, and both
  cheap. Rejected for now because they bound the damage without changing the ratio that makes the automation marginal at
  eight databases.
- **Keep the controller but require approval for each decision.** That is the admin API with extra steps: the operator
  still has to understand the decision to approve it, and now also has to understand the program that made it.
- **Keep it for adding databases, by hand for emptying.** Adding is the safe half — nothing freezes. Worth revisiting,
  but splitting the loop in two leaves both halves to be understood.
