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

Assumed, and to be confirmed (section 12): 10,000/s is a **short peak when sales open**, spread over
**many events**. All day at that rate would be 864 million orders.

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
measurement. Step 2 (section 11) tests whether capacity really grows with each database.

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
   - catalogue, users          |
   - shard directory           v
          ^              worker pods (one lease per job per shard)
          |                    |
   shard controller            v
   (adds, fills, drains,   RabbitMQ -> webhooks, reporting database
    removes shards)
```

- **Shard:** one database with a standby. It holds everything needed to sell and scan its events.
- **Slice:** the unit placed on a shard. A normal event (a product, with all its slots) is one slice. A
  very popular event is several slices, each with part of the stock.
- **Directory:** the table that says which shard each slice is on.
- **Shard controller:** a new small service that adds, fills, drains and removes shards.

### Where data lives

| Control database | Shard | Reporting database |
| --- | --- | --- |
| Organizations, users, partners, channels | Inventory, holds, carts, orders, payments | Sales rollups |
| Venues, products, slots, ticket types, prices | Tickets, scans, refunds, exchanges | Order search and lists |
| Signing keys | Idempotency, outbox, inbox and audit rows | Reconciliation findings |
| Shard directory | A read-only copy of its events' catalogue | |

An order's idempotency record, outbox events and audit rows stay in the same database as the order. That
keeps invariants 5 and 9 true with ordinary transactions. API pods cache control data, so an outage of
the control database stops admin changes, not sales.

Order lists and reports come from the reporting database and run a few seconds behind.
`GET /orders/{id}` goes to the shard and is always current.

## 4. Finding the right shard

Most requests carry only an ID (`/carts/{id}`, `/orders/{id}`), so **the slice number goes inside the
ID**. The shard number does not: a slice can move, and an ID printed on a ticket cannot.

1. New IDs are UUID version 8: a 48-bit time, a 32-bit slice number, 42 random bits.
2. The API reads the slice number and looks up the shard in its in-memory copy of the directory.
3. IDs made before Phase 2 are version 7. They all belong to slice 1, which is today's database.

| Request | How it is routed |
| --- | --- |
| Create cart | The optional new field `slotId`, otherwise any shard |
| Cart, order, refund, exchange | The slice in the ID |
| Scan | The slice in the ticket code (new codes carry it) |
| Payment webhook | The order ID already sent to the provider as metadata |

IDs can be guessed slightly more easily than today. That is acceptable because every read is already
checked against the caller's organization and channel, never protected by the ID alone.

### Stale directories

An API pod may not yet know that a slice has moved. It must never write to the old shard, so each shard
keeps its own `SliceOwnership (SliceId, Epoch, State)` table:

- Every write transaction takes a shared lock for its slice and checks that this shard owns it.
- Moving a slice takes the exclusive lock, so it waits for running writes and stops new ones.
- A pod that asks the wrong shard is told so, reloads the directory and retries once.

The shard decides, not the cache. This costs one cheap check per transaction, to be measured in step 2.

## 5. Adding and removing shards automatically

This is the part Kubernetes does not do. It can start a database, but it does not know which events to
put there or when the data in one is no longer needed. The shard controller does.

### Life of a shard

```
Provisioning -> Ready (empty, waiting) -> Active -> Draining -> Empty -> Archived -> Removed
                                             ^          |
                                             +----------+  (load came back)
```

| State | Meaning |
| --- | --- |
| Provisioning | Database and standby starting, schema applied, health and backup checked |
| Ready | Works, holds nothing. One or two are always kept ready |
| Active | Holds slices and accepts new ones |
| Draining | Accepts no new slices. Existing ones finish or move away |
| Empty | Owns no slices |
| Archived | Final backup taken **and test-restored** |
| Removed | Pods and disks deleted |

### When to add: ahead of time, from the sales calendar

A new database takes minutes and a sales opening takes seconds, so **reacting to load is too late**. We
have something better: every slot already has a `SalesOpenAt`.

1. Publishing an event reserves capacity: an expected peak in orders/s, entered by the organizer or
   estimated from the stock and past sales.
2. Every minute the controller adds up the reservations for the next 24 hours.
3. If they exceed 70% of what the active shards can do, it adds shards at least one hour ahead.
4. The same calendar raises the number of API pods before sales open.

Measured load is the second trigger, for slow growth: over 70% of a shard's rated orders/s for 10
minutes, commit p95 over 200 ms, or data in daily use over 70% of its memory. The last one matters
because Phase 1 failed at only 200 orders/s once its data outgrew memory. An unexpected rush is
handled by the waiting room, not by new databases.

### Where events go: the load balancing

- A new event goes to the active shard with the **most unreserved capacity** at that event's opening
  time. Two big events opening together therefore land on different shards.
- A very popular event is split into slices on different shards (section 6).
- If a shard is still overloaded, the controller moves its smaller, quieter slices away. Moving the
  busy one would add load to the shard that is already struggling.
- Limits on the controller: one move per shard at a time, no moves within an hour of a sales opening,
  and a pause between decisions so it does not move things back and forth.

### Moving a slice

| Step | What happens | Can buyers buy? |
| --- | --- | --- |
| 1. Copy | The slice's rows are copied to the target | Yes |
| 2. Catch up | Changes made meanwhile are streamed across | Yes |
| 3. Freeze | Exclusive slice lock; last changes applied | That slice waits, target under 5 s |
| 4. Check | Row counts, units held and sold, and money totals must match | Waits |
| 5. Switch | Target owns the slice with a higher epoch; directory updated | Yes, on the target |
| 6. Clean up | Old copy kept read-only for 7 days, then removed | Yes |

A failure before step 5 cancels the move and the source carries on. Ownership is switched off on the
source **before** it is switched on at the target, so a crash in between can pause sales but can never
let both sell. If the freeze passes its time limit, the move is cancelled and retried later.

### When to remove

**Mostly by waiting.** Events end. The controller stops placing events on a shard and lets it empty, so
little is moved. It starts draining when all of these hold:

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
- After payment, the order's shard sends "convert this hold" through its outbox. The other shard
  converts it, issues the tickets and answers. Each message is safe to repeat.
- If a hold has lapsed and the units cannot be taken again, that line is refunded. Phase 1 refunds the
  whole order; a partial refund is new behaviour to agree on.

An exchange between events on different shards works the same way. An order for one event, which should
be nearly all of them, still uses one shard and normal transactions.

## 8. The rest of the system

| Part | Design |
| --- | --- |
| API pods | Scale on requests in progress and CPU, with the sales calendar as a minimum (KEDA) |
| Connections | A pooler (PgBouncer) in front of each shard; 60 pods opening 20 connections to 30 shards would be 36,000 |
| Worker pods | Locks become one per job **per shard**, so shards are processed in parallel |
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

## 9. Which database

| | SQL Server, our routing | **PostgreSQL, our routing** | Citus (PostgreSQL extension) | CockroachDB |
| --- | --- | --- | --- | --- |
| Splits and balances by itself | No | No | Partly: moves shards when told to | Yes, by load |
| Knows our sales calendar | Yes | Yes | With our controller | Only by adding nodes early |
| Runs on Kubernetes | We manage standbys | CloudNativePG manages standbys and failover | We manage it | Has its own operator |
| Copying one slice | We build it | Built in (filtered logical replication) | Built in | Not needed |
| Work in this repo | Routing, mover | Routing and a port of all SQL | Port, new keys on every table | Port, plus retrying conflicting transactions |
| Licence | About $31,560 a shard | Free | Free, open source | Free under $10M yearly revenue, with telemetry on |
| Main risk | Cost | The port | One more layer to run | Speed on our workload is unknown |

The SQL Server figure is Microsoft's list price for Standard edition ($3,945 per two cores) on 16 cores.
For 30 shards that is about **$950,000**, before standbys. Developer edition is free but not for
production.

**Recommended: PostgreSQL with our own routing.** The unit of splitting is an event with a known opening
time and a known end, which a general-purpose database cannot use. It keeps ordinary fast transactions
on one shard. Phase 1's spec already lists PostgreSQL as an option.

CockroachDB is the serious alternative. It would replace sections 4, 5 and most of 7 with a product, and
is the better choice if that is worth more than control and speed. Because the difference is so large,
step 2 includes a short trial of both on our order workload before the choice is final.

## 10. What changes in the code

- **Routing** behind `ISqlConnectionFactory` and `TicketingDbContext`, which every repository already
  uses. Domain rules stay as they are.
- **`SliceId`** on every shard table, as part of the primary key. PostgreSQL can only filter a copy by
  columns in the key.
- **New:** shard controller, slice mover, waiting room, reporting database.
- **PostgreSQL port:** hand-written Dapper SQL, job locks, partitions and a new set of migrations.
- **API additions**, all optional for callers: `slotId` on cart creation, waiting room endpoints and
  token. A queued payment would add a "waiting for payment" state, which needs its own decision.
- **CLAUDE.md:** the ID rule, the database, and new packages (Npgsql, its EF Core provider, a Kubernetes
  client), each of which needs approval.

## 11. Steps

Each step ends with a load test, and the next one starts only if it passes.

| Step | Build | Done when |
| --- | --- | --- |
| 1. Kubernetes | Today's system unchanged, API pods scaling | Phase 1 load tests give the same results |
| 2. Routing and trial | Slices, directory, routing; events placed by hand. PostgreSQL and CockroachDB trial | 1, 2 and 4 shards measured; each added shard gives at least 80% of the first one's rate. Database chosen |
| 3. Port and cross-shard orders | PostgreSQL; section 7; reporting database | All existing tests pass; a killed pod at any point of a two-shard order still ends correct |
| 4. Mover and controller | Section 5 | A slice moves during a load test with 0 lost orders, 0 oversold and under 5 s pause. A shard is added, filled, drained and removed without help |
| 5. Popular events | Section 6 | A sold-out event under a rush sells exactly its stock |
| 6. Full scale | More shards | 10,000 orders/s for 5 minutes, then a clean reconciliation |

**Where.** FABRIC should do for steps 1 to 5, with small numbers. Its nodes there have 8 GB of memory
and leases are short, so everything must install from scripts. Step 6 needs about 30 database servers
and probably a few hours of rented cloud capacity. On FABRIC the controller can only use servers we
already reserved; adding servers by itself needs a cloud with a node autoscaler.

## 12. Decisions needed

| # | Question | Recommendation |
| --- | --- | --- |
| 1 | Short peak, or all day? | Short peak: 5 minutes at 10,000/s |
| 2 | Many events, or one? | Many. One event limited to 8 slices, with a waiting room |
| 3 | Which database? | PostgreSQL, confirmed by the trial in step 2 |
| 4 | May the controller delete shards by itself? | Everything automatic except the final deletion, at first |
| 5 | Refund one line if one event in a mixed cart is lost? | Yes, and keep the rest of the order |
| 6 | Is a minute's delay acceptable when disabling a user? | Yes; the Phase 1 spec already allows 60 s |

## 13. Sources

- Stripe: [rate limits](https://docs.stripe.com/rate-limits)
- PostgreSQL: [row filters for logical replication](https://www.postgresql.org/docs/18/logical-replication-row-filter.html)
- CloudNativePG: [replication](https://cloudnative-pg.io/docs/1.28/replication), [failover](https://cloudnative-pg.io/docs/1.29/failover)
- Citus: [cluster management](https://docs.citusdata.com/en/v12.1/admin_guide/cluster_management.html), [resharding without interruption](https://www.citusdata.com/blog/2022/09/19/citus-11-1-shards-postgres-tables-without-interruption/)
- CockroachDB: [load-based splitting](https://www.cockroachlabs.com/docs/v25.3/load-based-splitting), [licensing](https://www.cockroachlabs.com/docs/v25.3/licensing-faqs)
- SQL Server: [2022 pricing](https://www.microsoft.com/en-us/sql-server/sql-server-2022-pricing)
- KEDA: [cron scaler](https://keda.sh/docs/scalers/cron/). PgBouncer: [features by pooling mode](https://pgbouncer.org/features)
- Shopify, who move shops between databases in a similar way: [shard balancing](https://shopify.engineering/mysql-database-shard-balancing-terabyte-scale)

These were read as search summaries on 2026-12-27. Check prices and limits again before relying on them.
