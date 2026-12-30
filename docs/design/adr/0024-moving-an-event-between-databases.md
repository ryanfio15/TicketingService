# 0024. Moving an event between databases

- Status: accepted
- Date: 2026-12-29
- Deciders: maintainer

## Context

Adding and emptying databases needs events to move while they sell (design section 5). [ADR 0023](0023-a-database-checks-that-it-owns-an-event.md)
made sure that only the owner sells. This decides how the rows get to the new database, and what happens when the
program doing it is stopped halfway.

## Decision

1. **`SliceMover` copies the event's rows while it sells**, then what changed meanwhile, until a round is short or no
   longer gets shorter. SQL Server's change tracking lists the changes. Every table in `SliceMap` moves, with its owned tables.
2. **The two copies are compared twice: once while the event still sells, and once in the pause** (changed
   2026-12-30, see the consequences). The first comparison reads every row of the event and may take as long as it
   likes. It proves nothing about rows that change afterwards, so the mover keeps a list of what it copies from then
   on, and the pause compares only that list.
3. **Then buyers wait.** New requests wait, running ones get a second to finish, the event is frozen, the last changes are
   copied and the two copies compared: the number of rows in each table, and a checksum over every column. If that
   would take over 5 seconds, or anything differs, the event goes on selling where it was and the move is tried again.
4. **The old database gives the event up before the new one gets it.** The old one's own record is the point of no
   return: until then a move is undone, after that it is completed. `SliceMoves` in the control database remembers
   moves that a stopped program left behind, and locks allow one move per database.
5. **The mover sees hidden rows without a way around the row filter.** Inside its transaction it marks the event as
   owned, and marks it back before the commit. Nobody else ever sees the change.
6. **Idempotency records, payment notices and task receipts move too**, so a repeated request gets its first answer. The
   organization's signing keys are copied, because each database makes its own and gates look them up there.
7. **The reporting copy pauses during the switch and then goes back** to where the new database was before the first row
   arrived. It passes over those rows while they are hidden.
8. **The old copy is deleted after 7 days**, and only when another database confirms that it sells the event with a
   newer epoch.

## Consequences

- The mover needs rights that the API and worker should not have: `ALTER` on the tables, to record changes in those the
  reports do not need. It does so only during a move, because recording costs every sale something.
- Every shard has to record changes (`EXEC dbo.StartChangeTracking`), which the reporting database needs anyway.
- An order for two events has to stay on the path it began on. When its second event moved into the order's own
  database after its tickets were sold there, the order looked as if they were gone and was partly refunded. The tests
  found this. Tasks that were handed out now decide, not where the events are.
- "Is this event in my database?" is now asked of that database, instead of an answer up to 5 seconds old.
- Measured on a laptop: an event with 100,000 orders moved in 84 seconds, and buyers waited 3.1 of them. The comparison
  took 1.9, and grows with the event. An event too big to compare in time does not move; it is split instead
  (design section 6).
- **Idempotency records are not recorded by change tracking** (changed 2026-12-30, after the load test). Every request
  writes them, and the list of changes puts them all on one page: orders took 10 seconds during a move. The mover looks
  for new records by their number instead, and looks again at those that were unfinished.
- **The mover looks rows up one by one, by their key.** Left to itself, SQL Server read whole tables for every batch,
  which no small test showed.
- **The comparison was too slow for the pause on a big target database,** so the move never finished (seen 2026-12-30,
  `tests/load/README.md`). Reading every row of the event meant a seek per row into pages that were not in memory: the
  source did its half in 0.9 s, the target ran out of the 5 s again and again. **Fixed by comparing twice** (decision 2).
  The first comparison also leaves the target's pages in memory for the second.
- **What the pause can no longer notice: a row of the target damaged after the first comparison, which then never
  changes.** The pause only looks at what was copied since. That window was covered before and is not now, which is the
  price of the fix. It is narrow — only the mover writes to an arriving event's rows, and ADR 0023 hides and refuses
  everybody else's writes — and the alternative was a move that never completes at all. A difference found by the first
  comparison means nothing on its own, because a row changed after it was copied is different until the next round
  copies it; so it is only reported, and the pause then falls back to comparing every row, which is slow but never
  wrong.
- **A move that fails waits twice as long before each further attempt**, up to `LongestRetrySeconds`. Every attempt
  that reaches the pause makes that event's buyers wait whether it succeeds or not, so attempts at a fixed interval
  spend those waits for nothing.
- Messages that are marked as sent during the last moment of a move are sent again by the new database.

## Alternatives

- **Transactional replication.** It copies just as well, but has to be set up and removed for every move, and says
  nothing about when to switch.
- **Always on availability groups or log shipping.** They move whole databases, not single events.
- **Write to both databases during the move.** Shorter pause, but every sale would depend on both.
