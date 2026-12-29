# 0021. Lists and reports read a copy of every shard

- Status: accepted
- Date: 2026-12-29
- Deciders: maintainer

## Context

Order lists and reports span events, and events are spread over several databases (ADR 0017). Until now they asked
every database and added up the answers. That has three problems:

- if one database is down, there is no list and no report at all;
- every list costs every database something, and adding databases makes it worse;
- an order across databases (ADR 0019) has its prices in one and its tickets in another, so no single database can
  count it. Sales reports left out the events that were elsewhere.

## Decision

1. **One reporting database has the same tables as a shard and the rows of all of them** that lists and reports
   need. The queries stay as they were and run on one database. It is set with `ConnectionStrings:Reporting`:
   required with several databases, optional with one. Without it, everything is read from the source.
2. **The worker copies what changed every two seconds.** SQL Server's change tracking says which rows those are.
   The current row is copied whole, so doing it twice changes nothing, and a pass that stopped half-way is done
   again. This follows ADR 0009: no counting of events, which is wrong forever once one is missed.
3. **Each pass starts where the one before last began.** SQL Server does not promise that a transaction's rows can
   be read as soon as its version number can, so every change is looked for twice.
4. **If a shard no longer remembers the changes, everything is copied again.** It remembers two days. This is also
   how a new reporting database is filled.
5. **Until every shard has been copied once, lists and reports answer `503 REPORTING_NOT_READY`.** A report that
   leaves a database out looks like a correct one.
6. **`computedAt` says how current a report is,** going by the database that was copied longest ago. The gauge
   `ticketing.reporting.lag` shows it per database.
7. **Reading one order stays on its shard** and is always current. So do the audit log, the product list and the
   daily reconciliation, which still ask every database.
8. **Sales rollups are computed once, in the reporting database,** from the copied rows. An organization with no
   rollups gets its whole history.

Tracking is switched on by a stored procedure, `StartChangeTracking`, and not by the migration. It costs something
on every sale, and an installation with one database does not need it.

## Consequences

- If a database is down, lists and reports still answer, with what it last sent.
- An order can take a few seconds to appear in the list. Sales reports are up to a minute behind, as before.
- The stock report may show a difference of a few units for some seconds while an event sells, because its counters
  and its tickets are copied one after the other. The daily check compares them in the shard and is not affected.
- The `eTag` of an order in a list is the copy's. No order request takes one.
- Deletions are not copied, because the system deletes none of these rows. Somebody who removes one from a shard
  by hand has to remove it from the reporting database too. If in doubt, empty that database: it fills itself.
- Tracking makes the database part of a sale slower: about 12% fewer sales per second on a laptop, 451 instead of
  510 on average. The runs differed by more than that, so this needs measuring again on real servers.
- One shard was copied at 1,300 to 1,800 orders/s on the same laptop, most of it spent on writing the indexes of the
  reporting database. Whether one reporting database keeps up with 10,000 orders/s has not been measured.
- The reporting database receives every order and ticket of every shard, so it grows with all of them and is the
  next thing to split if it cannot keep up. Splitting by organization would work, because no list spans two.

## Alternatives

- **Events through RabbitMQ,** as the design first said. Nothing here reads from it yet, an event can be missed or
  arrive twice, and scans and stock counters have no events.
- **SQL Server replication or a readable copy of each shard.** That makes one copy per database, and the reports
  would still have to ask all of them.
- **An index on `rowversion`.** It would grow with the tables forever. Change tracking keeps two days.
