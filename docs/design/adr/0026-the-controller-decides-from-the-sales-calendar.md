# 0026. The controller decides from the sales calendar

- Status: accepted
- Date: 2026-12-30
- Deciders: maintainer

## Context

[ADR 0024](0024-moving-an-event-between-databases.md) moves events and [ADR 0025](0025-databases-come-and-go.md) adds and
removes databases. Somebody has to decide when. A new database takes a minute or more, and a sales opening takes
seconds, so waiting for the load to come is too late (design section 5).

## Decision

1. **A program of its own, `Ticketing.Controller`,** because it needs administrator rights on the database servers. Only
   one works at a time; a second one takes over.
2. **It plans with the sales openings.** Publishing a product can say how many orders per second to expect. Without that,
   the stock is taken to sell out in 10 minutes, with 2 tickets to an order. Measured orders count as well, over 10
   minutes.
3. **Every minute it adds up what opens in the next 24 hours.** Above 70% of what the active databases can carry, it takes
   back one that was being emptied, uses the spare one, or creates more. One spare is always kept ready.
4. **A new event goes where the most room is.** Nobody knows its sales opening yet when it is created, so after it is
   published it may move, once, to a database where it fits.
5. **It empties a database** that had under 30% to do for a day, when the others stay under 60% for the next 7 days without
   it. Databases listed in the settings are never emptied by it.
6. **Moves are kept apart:** one per database at a time, none within an hour of a sales opening on either database, and an
   event that moved stays for an hour. When the rush is on already, the busiest event is not the one that moves.
7. **The deciding is one class without any database in it,** `ShardPlanner`. It is given what is known and returns what to
   do. It remembers nothing, so a decision that failed is simply made again.
8. **If one database does not answer, nothing is decided.** A plan that leaves a database out would be wrong.
9. **`Controller:MaxShards` is a hard limit,** so that a wrong number cannot create databases without end.

## Consequences

- Without the controller everything goes on selling. Nothing is added, moved or emptied.
- An event that no database can carry alone is reported in the log. Splitting it is step 6.
- Sales that open the moment the product is published cannot be planned for. They only show up as measured load.
- Two things in the design are not built: adding databases because commits are slow, and because the data outgrows the
  memory. Both need numbers from real servers.
- How much a database can carry is a setting, `ShardPool:RatedOrdersPerSecond`, and has to be measured for the machine.
- New orders are counted with change tracking, which every shard has anyway. That needs no extra index.

## Alternatives

- **React to load only,** as autoscalers do. Simpler, and always a few minutes late for the one moment that matters.
- **Inside the worker.** One program less, but then the worker would have administrator rights on every database.
- **Let a person decide.** Every step can still be stopped by stopping the controller, but the point was to need nobody.
