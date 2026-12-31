# Phase 2: scaling out to 10,000 orders a second

- Status: **proposed**, for review. Nothing here is built, and no code starts until M6 is closed.
- Date: 2026-12-27
- Builds on: `phase1.md` sections 6, 9 and 13. Decisions agreed from section 12 become ADRs.

## 1. Goal

| Measure | Phase 1 (measured) | Phase 2 target |
| --- | --- | --- |
| Order commits | 200/s sustained, 500/s at the limit | 10,000/s across all shards |
| Order latency, excluding the provider | p95 49 ms at 200/s | p95 under 300 ms |
| Oversold units | 0 | 0 |
| Adding and removing capacity | by hand | automatic, for the API, the workers and the databases |

**This is a learning target, not a forecast.** The aim is to find out what 10,000 orders/s takes at every
layer. We build the sharding for real, measure it with 1, 2 and 4 shards, and work out the full size from
that. We do not plan to run the full size.

The target is a short peak when sales open, spread over many events. All day at that rate would be 864
million orders.

**One event cannot use 10,000 orders/s for long.** A slot holds at most 50,000 units (Phase 1). At two
tickets an order that is 25,000 orders, sold out in 2.5 seconds. So the total has to come from many
events, and one popular event needs a waiting room more than it needs a huge rate.

## 2. What limits us today

Kubernetes adds copies of things that keep no state. These parts do keep state, or are limited:

| Part | Today | Problem at 10,000/s |
| --- | --- | --- |
| SQL Server | One, 16 cores and 8 GB in the test | Reached its limit at about 500 orders/s |
| User status and channel | Read from SQL on every request or hold | One shared database would be read tens of thousands of times a second |
| Worker jobs | One instance per job (ADR 0012) | One outbox dispatcher for every order |
| Order reconciler | One order at a time, 500 a pass | Too slow |
| One slot's stock | One row | Every buyer of an event waits for the same row lock |
| Payment provider | Called once per checkout | Stripe's default live limit is 100 requests/s for the account |

**Size estimate.** Planning each database at 70% of the measured limit gives 350 orders/s, so
10,000/s needs **29 databases of the tested size, plus one spare**. That is arithmetic, not a
measurement. Step 3 (section 11) tests whether capacity really grows with each database.

| Part at 10,000/s | Rough estimate |
| --- | --- |
| Traffic | 30,000 API calls/s (cart, item, checkout), up to 10,000 payment notifications/s |
| API | Up to 40 servers with 8 cores: 320 cores |
| Databases | 30 with 16 cores: 480 cores, or 960 with standbys |
| Redis and RabbitMQ | 3 servers each as a start. Measured: one Redis carries 40,000 calls/s with its core full; one RabbitMQ carries 10,000 stored events/s, but not 20,000 |
| Total | About 1,300 cores |

This is probably high. In one test at 500 orders/s the database's processors were about half idle: it was
waiting for a lock, not for computing power. Shards with more memory and faster disks may do more each.

## 3. Overview

```
             buyers and partners
                     |
              ingress (TLS)
                     |
        waiting room (busy events only)
                     |
     API pods (stateless, scale with load) ---- Redis (cache, rate limits)
          |                    |
          | which shard?       | orders, holds, tickets
          v                    v
   control database      shard 1   shard 2   ...   shard N
   - organizations       each: one primary, one standby
   - venues, users             |
   - shard directory           v
          ^              worker pods (one lease per job per shard)
          |                    |
   shard operations            v
   (adds, fills, drains,   RabbitMQ -> webhooks
    removes shards)            reporting database (copied from every shard)
```

- **Shard:** one database with a standby. It holds everything needed to sell and scan its events.
- **Slice:** the unit placed on a shard. A normal event (a product, with all its slots) is one slice. A
  very popular event is several slices, each with part of the stock.
- **Directory:** the table that says which shard each slice is on.
- **Shard operations:** a small privileged service that adds, fills, drains and removes shards **when a person asks
  it to**. It was built to decide that for itself from the sales calendar; that half was removed on 2026-12-30
  ([ADR 0028](adr/0028-shards-are-controlled-by-a-person.md)). Where this document below says the controller decides
  something, read it as what an operator decides, with the same figures in front of them.

### Where data lives

| Control database | Shard | Reporting database |
| --- | --- | --- |
| Organizations, users, partners, channels | Inventory, holds, carts, orders, payments | Sales rollups |
| Venues | Tickets, scans, refunds, exchanges | Order search and lists |
| Shard directory | Its events' products, slots, ticket types and prices | Reconciliation findings |
| | Idempotency, outbox, inbox and audit rows; signing keys | |
| | A read-only copy of venues, partners and channels | |

This changed while step 1 was built: an event's catalogue is on its shard only, not in the control database
with a copy. [ADR 0017](adr/0017-ids-name-their-slice-and-events-live-on-shards.md) says why.

An order's idempotency record, outbox events and audit rows stay in the same database as the order. That
keeps invariants 5 and 9 true with ordinary transactions. API pods cache control data, so an outage of
the control database stops admin changes, not sales.

Order lists and reports come from the reporting database and run a few seconds behind. The worker copies the rows
that changed on each shard ([ADR 0021](adr/0021-lists-and-reports-read-a-copy-of-every-shard.md)).
`GET /orders/{id}` goes to the shard and is always current.

## 4. Finding the right shard

Most requests carry only an ID (`/carts/{id}`, `/orders/{id}`), so **the slice number goes inside the
ID**. The shard number does not: a slice can move, and an ID printed on a ticket cannot.

1. New IDs are UUID version 8: a 48-bit time, a 32-bit slice number, 42 random bits.
2. The API reads the slice number and looks up the shard in its in-memory copy of the directory.
3. IDs made before Phase 2 are version 7. They all belong to slice 1, which is today's database.

| Request | How it is routed |
| --- | --- |
| Create cart | The optional new field `slotId`, otherwise the first shard |
| Cart, order, refund, exchange | The slice in the ID |
| Scan | The ticket ID in the barcode. A code typed by hand is looked up on every shard |
| Payment webhook | The order ID already sent to the provider as metadata |

IDs can be guessed slightly more easily than today. That is acceptable because every read is already
checked against the caller's organization and channel, never protected by the ID alone.

### Stale directories

An API pod may not yet know that a slice has moved. It must never write to the old shard, so each shard
keeps its own `SliceOwnership (SliceId, Epoch, State)` table:

- Every write transaction takes a shared lock for its slice and checks that this shard owns it.
- Moving a slice takes the exclusive lock, so it waits for running writes and stops new ones.
- A pod that asks the wrong shard is told so, reloads the directory and retries once.

The lock is a shared lock on the slice's row in that table. The shard decides, not the cache. The check costs at most
10% of the sales rate on a laptop. Rows of slices that a shard does not own are hidden from every query by a row filter
([ADR 0023](adr/0023-a-database-checks-that-it-owns-an-event.md)).

## 5. Adding and removing shards automatically

This is the part Kubernetes does not do. It can start a database, but it does not know which events to
put there or when the data in one is no longer needed. An operator does, through `Ticketing.ShardOps`.

It creates and removes shards through one interface with two versions: a **database** in one shared SQL
Server for development, and a **SQL Server of its own** on Kubernetes. All the rules below are the same for
both, so they can be built and tested on a laptop.

### Life of a shard

```
Provisioning -> Ready (empty, waiting) -> Active -> Draining -> Empty -> Archived -> Removed
                                             ^          |
                                             +----------+  (load came back)
```

| State | Meaning |
| --- | --- |
| Provisioning | Database and standby starting, schema applied, venues and channels copied |
| Ready | Works, holds nothing. One or two are always kept ready |
| Active | Holds slices and accepts new ones |
| Draining | Accepts no new slices. Existing ones finish or move away |
| Empty | Owns no slices |
| Archived | Final backup taken **and test-restored**. Nothing connects to it any more |
| Removed | Pods and disks deleted |

The list is a table in the control database. Every process reads it every few seconds, so nothing is restarted
([ADR 0025](adr/0025-databases-come-and-go.md)).

### When to add: ahead of time, from the sales calendar

A new database takes minutes and a sales opening takes seconds, so **reacting to load is too late**. We
have something better: every slot already has a `SalesOpenAt`.

1. Publishing an event reserves capacity: an expected peak in orders/s, entered by the organizer or
   estimated from the stock and past sales.
2. `Ticketing.ShardOps list` adds up the reservations for the next 24 hours and shows them per database.
3. If they exceed 70% of what the active shards can do, **an operator adds a shard** at least one hour ahead.
   Until [ADR 0028](adr/0028-shards-are-controlled-by-a-person.md) a program did steps 2 and 3 every minute.
4. The same calendar raises the number of API pods before sales open.

**This is the part that is now a person's job, and it is the one with a deadline.** Nothing watches the calendar out
of hours. The decision does not have to be fast — openings are known days ahead — but it does have to be remembered.

Measured load is the second trigger, for slow growth: over 70% of a shard's rated orders/s for 10
minutes, commit p95 over 200 ms, or data in daily use over 70% of its memory. Only the first of the three is
built so far. The last one matters
because Phase 1 failed at only 200 orders/s once its data outgrew memory. An unexpected rush is
handled by the waiting room, not by new databases.

### Where events go: the load balancing

- A new event goes to the active shard with the **most room** in the next day; that placement is still automatic, and
  needs no judgement. Its own opening time is only known once it is published. If two big events then open together on
  one shard, an operator moves one.
- A very popular event is split into slices on different shards (section 6).
- If a shard is still overloaded, move its smaller, quieter slices away. Moving the
  busy one would add load to the shard that is already struggling.
- Limits that remain in the machinery: one move per shard at a time, and a move whose pause would run over 5 s is
  undone and can be tried again. **No move within an hour of a sales opening** used to be enforced by the planner and
  is now the operator's judgement ([ADR 0028](adr/0028-shards-are-controlled-by-a-person.md)).

### Moving a slice

| Step | What happens | Can buyers buy? |
| --- | --- | --- |
| 1. Copy | The slice's rows are copied to the target | Yes |
| 2. Catch up | Rows changed meanwhile are copied again, until few are left | Yes |
| 3. Freeze | Exclusive slice lock; last changes applied | That slice waits, target under 5 s |
| 4. Check | Row counts and a checksum over every column must match | Waits |
| 5. Switch | Target owns the slice with a higher epoch; directory updated | Yes, on the target |
| 6. Clean up | Old copy kept read-only for 7 days, then removed | Yes |

SQL Server's built-in change tracking lists the rows that changed, so the mover only has to copy them. It
reports primary keys, and each key or its row names the slice ([ADR 0024](adr/0024-moving-an-event-between-databases.md)).
Filtered transactional replication could do the copying instead, but it has more parts to run
and to clean up after each move.

A failure before step 5 cancels the move and the source carries on. Ownership is switched off on the
source **before** it is switched on at the target, so a crash in between can pause sales but can never
let both sell. If the freeze passes its time limit, the move is cancelled and retried later.

### When to remove

**Mostly by waiting.** Events end. An operator stops placing events on a shard (`drain`) and lets it empty, so
little is moved. Draining is worth starting when all of these hold:

- the other shards can carry the next 7 days of reservations at under 60%;
- the shard has been under 30% of its rated load for 24 hours;
- more than the minimum number of shards would remain.

Finished events move to an archive shard after their refund window closes. Orders are never deleted
(invariant 8); they are moved.

**A shard is deleted only when every check passes:**

- it owns no slices, and its 7-day copies have expired;
- no unsent outbox events, webhooks, pending payments or pending refunds;
- its last daily reconciliation has no findings;
- its final backup was restored into a scratch database and its totals match.

At first a person approves each deletion. Everything before it is automatic. The approval can be dropped
once enough removals have gone well, because this is the one step that cannot be undone.

### If something fails

| Failure | Effect |
| --- | --- |
| Controller down | No shards added or moved. Sales continue |
| Control database down | Pods use their cached directory. Sales continue, admin changes stop |
| One shard's primary down | Its events pause until the standby takes over. Other shards are unaffected |
| Shard restored from an old backup | It starts with every slice disabled until its epochs are compared with the directory |

## 6. Very popular events

1. **Waiting room.** Buyers get a place in line, and are let in at the rate the event's shards are
   measured to handle. Entry is a short signed token checked by the API.
2. **Slices.** The stock is divided over 2 to 8 slices on different shards. A cart gets one by hashing
   the caller and its idempotency key, so a retry reaches the same place. Each slice keeps today's
   atomic `UPDATE`, so no slice can oversell and therefore neither can the event.
3. **Running low.** If a slice is short of units, the API tries the others before answering
   `409 INVENTORY_INSUFFICIENT`. The worker also evens out stock: it takes units from one slice first
   and adds them to another second. A crash in between leaves units unsold for a moment, never oversold.

Limits that cover the whole event need care. Total promo uses are divided like stock. Per-customer
limits are counted on one slice chosen from the customer reference.

## 7. Carts that span events

Two events may be on two shards, which cannot share a transaction. Phase 1 is already close to
handling this: checkout commits the order first and converts the holds afterwards, on a separate
connection, with the reconciler finishing anything interrupted.

- The cart and order live on the shard of the cart's **first** event.
- Holds and tickets live with their own event, so stock and scans stay on one shard.
- After payment, the order's shard saves one task per event with the payment. The API, or the worker if the
  API stopped, asks each event's shard to convert the holds and issue the tickets. The shard does that in one
  transaction with a receipt, so a task is safe to repeat. The order is confirmed with the last answer
  ([ADR 0019](adr/0019-orders-across-shards-are-finished-by-tasks.md)).
- If an event's holds have lapsed, only that event is refunded. Phase 1 refunds the whole order.
- A refund takes the tickets back in each event's database first, then pays for those that came back. For a
  cancelled event it is the event's shard that asks the order's shard to pay
  ([ADR 0020](adr/0020-refunds-across-shards-take-the-tickets-first.md)).

An exchange between events on different shards takes the new units first, then the old tickets, and then issues the
new ones ([ADR 0022](adr/0022-exchanges-across-shards-take-the-new-units-first.md)). An order for one event, which should
be nearly all of them, still uses one shard and normal transactions.

## 8. The rest of the system

| Part | Design |
| --- | --- |
| API pods | Scale on requests in progress and CPU, with the sales calendar as a minimum (KEDA) |
| Connections | Each pod keeps at most 20 per shard. With 60 pods that is 1,200 on each shard, to be load tested |
| Worker pods | Locks become one per job **per shard**, so shards are processed in parallel. The lock already lives in the database it protects (ADR 0012) |
| Redis | A cluster, for cache and rate limits. User status and channel settings are cached for up to 60 s, which means a disabled user can keep working for up to a minute |
| RabbitMQ | Three nodes, with events spread over several queues by slice |
| Payments | A shared limiter in front of the provider; checkouts beyond the limit wait in line |
| Reconciliation | Runs per shard in parallel, then compares one total with the provider |
| Schema changes | Applied to one shard first, then the rest. Every change must work with the previous version of the code |
| Monitoring | Load, latency, memory, lag and time to the next sales opening, per shard |

**Payments can cap everything.** Stripe's documented default is 100 requests/s for a live account and
each paid checkout needs at least one. Without a higher limit, paid sales stop at about 100/s whatever
the databases can do. Free and on-account partner orders do not use the provider. Load tests use the
fake gateway; Stripe asks not to be load tested.

## 9. Which database: SQL Server

**We stay on SQL Server 2022** (agreed 2026-12-28). Routing, balancing and shard operations would be the same
on any database. SQL Server keeps the tuned SQL, the job locks, the partitions and the load test results, so
the only new thing is the sharding itself.

| | **SQL Server** | PostgreSQL | CockroachDB |
| --- | --- | --- | --- |
| Work first | None | Port all SQL and migrations, tune again | Port, plus retrying conflicting transactions |
| Splits and balances by itself | No, we build it | No, we build it | Yes |
| Standby and failover on Kubernetes | Set up by hand | Free operators do it | Built in |
| Memory for a small shard | 2 GB minimum | Less | Not checked |
| Licence for learning | Free (Developer edition) | Free | Free, with telemetry on |
| Licence in production, 30 shards | About $950,000 before standbys | Free | Free under $10M yearly revenue |

**Free use.** Developer edition has every feature and no limit on the number of shards, but may only be used
for development and testing. Express is free in production too, but uses only 4 cores and about 1.4 GB of
memory for data, and Phase 1 slowed down badly with nearly 3 GB.

**If this ever goes into production,** licence cost is the reason to look at PostgreSQL again. The figure is
the list price of Standard edition, $3,945 per two cores, on 16 cores a shard. Keeping shard SQL inside
Infrastructure, as today, keeps that option open.

## 10. What changes in the code

- **Routing** behind `ISqlConnectionFactory` and `TicketingDbContext`, which the repositories already use.
  Domain rules stay as they are.
- **`SliceId`** on every shard table, as part of the primary key, added in step 5 when slices can move. Until
  then the ID alone says it. Existing rows are slice 1.
- **New:** shard operations, slice mover, waiting room, reporting database.
- **API additions**, all optional for callers: `slotId` on cart creation, waiting room endpoints and token. A
  queued payment would add a "waiting for payment" state, which needs its own decision.
- **CLAUDE.md:** the ID rule, and a Kubernetes client package, which needs approval.

## 11. Steps

Each step ends with a test, and the next one starts only if it passes.

| Step | Build | Where | Done when |
| --- | --- | --- | --- |
| 1. Routing (**built**) | Slices, directory, routing. New events go to the emptiest of several databases in one SQL Server | Laptop | All existing tests pass with 1 and with 3 shards |
| 2. Kubernetes (**done**) | API, worker and one shard, with API pods scaling | FABRIC | Phase 1 load tests give the same results |
| 3. Measure (**done**) | 1, 2 and 4 shards, **each on its own server** | FABRIC | Each added shard gives at least 80% of the first one's rate, or we know what stops it |
| 4. Orders across shards | Section 7 and the reporting database | Laptop | A process killed at any point of a two-shard order still ends correct |
| 5. Mover and operations (**done**) | Section 5 | Laptop, then FABRIC | A slice moves during a load test with 0 lost orders, 0 oversold and under 5 s pause. A shard is added, filled, drained and archived on request |
| 6. Popular events | Section 6 | Laptop, then FABRIC | A sold-out event under a rush sells exactly its stock |
| 7. Write-up | What 10,000 orders/s needs at each layer, from the measurements | | Every figure in section 2 is measured or marked as an estimate |

**Step 3 result (2026-12-28).** With databases of 4 cores, 1, 2 and 4 shards sold 200, 400 and 800 orders/s
within the 300 ms target. At full speed, four did 91% of four times one. Every request asked the
control database about the user; remembering the answer for a minute raised four shards to 900/s. With all 16
cores per database, the API servers are the limit: about 280 orders/s for each 8-core server, so about 36 of them
for 10,000/s (checkout only, extrapolated from five). Details are in [`tests/load/README.md`](../../tests/load/README.md).

**Step 5 result (2026-12-30).** On FABRIC three more SQL Servers were started and 12 events spread over them
while they sold. Eleven moves made buyers wait 1.7 to 3.7 s, no order was lost and nothing oversold. An emptied database was
backed up and then deleted after approval. Emptying another one got stuck, because comparing the two copies took
too long on a first database with 300,000 orders; the copies are compared before the pause since then (ADR 0024),
**which no run has confirmed yet.** It only works before a database is overloaded, so the calendar has to act
early. Orders were within the 300 ms target up to 300/s, and not while events moved at 400 and 500/s.

**Laptop.** Docker has about 4 GB, enough for one SQL Server holding ten or more small databases. That tests
the logic. It says nothing about speed, because the shards share one machine.

**FABRIC.** Four shards need three more database servers than today; whether the project's quota allows them
has not been checked. The current lease ends 2026-12-30, and leases are short, so everything must install
from scripts. Only servers already reserved there can be used. One shard gets a standby, to test
failover.

**What four shards cannot show.** Limits that only appear at full size, such as the load on Redis, RabbitMQ
and the control database. For those, step 3 also drives each one alone at its 10,000 orders/s share, as far
as the servers allow.

## 12. Decisions

| # | Question | Answer |
| --- | --- | --- |
| 1 | What is 10,000/s for? | **Agreed:** a learning target, measured with 1, 2 and 4 shards |
| 2 | Which database? | **Agreed:** SQL Server 2022, Developer edition |
| 3 | How far is one popular event split? | Open. Recommended: at most 8 slices, with a waiting room |
| 4 | May a program delete shards by itself? | **Agreed 2026-12-30 (ADR 0028):** no, and it decides none of the rest either. A person asks; the program carries it out. Deletion needs a second, explicit approval |
| 5 | Refund one event if it is lost from a mixed cart? | **Agreed:** yes, and keep the rest of the order |
| 6 | Is a minute's delay acceptable when disabling a user? | **Agreed:** yes |

## 13. Sources

- Stripe: [rate limits](https://docs.stripe.com/rate-limits)
- SQL Server: [2022 pricing](https://www.microsoft.com/en-us/sql-server/sql-server-2022-pricing), [Express limits](https://www.microsoft.com/en-us/download/details.aspx?id=108836)
- SQL Server on Linux: [memory minimum](https://learn.microsoft.com/en-us/sql/linux/install-upgrade/setup?view=sql-server-ver17), [editions](https://learn.microsoft.com/en-us/sql/linux/sql-server-linux-editions-and-components-2022?view=sql-server-ver17), [change tracking](https://learn.microsoft.com/en-us/sql/relational-databases/track-changes/work-with-change-tracking-sql-server?view=sql-server-ver17)
- PostgreSQL on Kubernetes: [CloudNativePG failover](https://cloudnative-pg.io/docs/1.29/failover)
- CockroachDB: [load-based splitting](https://www.cockroachlabs.com/docs/v25.3/load-based-splitting), [licensing](https://www.cockroachlabs.com/docs/v25.3/licensing-faqs)
- KEDA: [cron scaler](https://keda.sh/docs/scalers/cron/)
- Shopify, who move shops between databases in a similar way: [shard balancing](https://shopify.engineering/mysql-database-shard-balancing-terabyte-scale)

These were read as search summaries on 2026-12-27 and 28. Check prices and limits again before relying on
them. Filtered transactional replication is from general knowledge and has not been checked.
