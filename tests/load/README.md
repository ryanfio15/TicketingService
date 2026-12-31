# k6 load tests

Spec §1's scale targets, as runnable checks. Spec §14's done criteria require these to pass
**with two API instances**, which is the point: a limit that holds on one instance and not on two
is not a limit, and several of this system's mechanisms (Redis rate-limit counters, the atomic
hold statement, the idempotency index) exist precisely to survive being run twice at once.

## Targets these scripts assert

| Script | Measure | Target |
| --- | --- | --- |
| `availability-read.js` | Availability read throughput | 2,000 req/s sustained |
| `availability-read.js` | Availability read latency | p95 < 50 ms (cached) |
| `order-commit.js` | Order commits | 200/s sustained, 500/s burst |
| `order-commit.js` | Order commit latency | p95 < 300 ms, excluding the provider |
| `redemption-scan.js` | Validation scan latency | p95 < 100 ms |
| `oversell.js` | Oversold units | exactly 0 |
| `order-move.js` | Orders while events move between databases | p95 < 300 ms, none failed |

## Running them

Two API instances behind a load balancer, the worker running, and the stack up. From
PowerShell 5.1:

```powershell
docker compose up -d --wait

# Two instances on different ports.
$env:ASPNETCORE_URLS = 'http://localhost:5070'
Start-Process dotnet -ArgumentList 'run --project src/Ticketing.Api --no-launch-profile'
$env:ASPNETCORE_URLS = 'http://localhost:5071'
Start-Process dotnet -ArgumentList 'run --project src/Ticketing.Api --no-launch-profile'

Start-Process dotnet -ArgumentList 'run --project src/Ticketing.Worker'

# Seed the fixtures the scripts need, and capture the ids they print.
dotnet run --project src/Ticketing.Api -- --seed

k6 run tests/load/availability-read.js
```

Each script takes its target through `BASE_URL` and a token through `TOKEN`, so the same script
runs against one instance, two behind a proxy, or staging:

```powershell
$env:BASE_URL = 'http://localhost:5070'
$env:TOKEN = '<a staff access token>'
k6 run tests/load/availability-read.js
```

Raise the rate limits for the run, or one test user is refused after 600 reads a minute. Set
`RateLimiting__Policies__read__PermitLimit` and the same for `cart`, `checkout` and `redeem`.

`SLOT_ID` in `order-commit.js` can be several ids separated by commas, to spread orders over events. If
they belong to different products, give `TICKET_TYPE_ID` one ticket type for each, in the same order.

## Results

FABRIC testbed, 2026-12-27: two API servers (8 cores each) behind nginx with TLS, and SQL Server on 16
cores with 8 GB of RAM and network storage.

| Measure | Target | Result |
| --- | --- | --- |
| Availability reads, 2,000/s for 5 min | p95 < 50 ms | **Pass:** 2.8 ms, no failures |
| Orders, 200/s for 5 min | p95 < 300 ms | **Pass:** 49 ms in all three runs |
| Orders, 500/s for 1 min | p95 < 300 ms | **Not reliably:** p95 204, 509 and 1,270 ms in three runs |
| Ticket scans, 200/s for 3 min (refused scans) | p95 < 100 ms | **Pass:** 4 ms |
| Oversell, 5,000 tries for 1,000 units | 0 oversold | **Pass:** exactly 1,000 held |

The order results are three runs over 20 events, each on a new database with the worker running. No
order failed, and at most 95 of 90,000 were not started in time. Reads and scans were measured earlier
the same day, before the fixes below.
**What the burst needed.** The first version reached 310 to 330 orders/s. Three things held it back, and a fourth slowed the worker:

- Every hold created a table variable, and those queued in `tempdb`. The SQL now uses plain variables.
- Every new row in `IdempotencyRecords` went to the same page. The table now has 16 partitions (ADR 0016).
- The worker read the whole `OutboxMessages` table every second or two. Both queries now have an index
  that holds only waiting events, in time order.
- The worker saved after every event it published. It now saves once per batch, and clears 20,000 waiting
  events in about 11 seconds instead of 32 (ADR 0013).

**The database has to fit in memory.** With 8 GB of RAM, SQL Server had under 3 GB for data. Once the
load tests had grown the database to about 5 GB, even 200 orders/s failed (p95 4.6 s), with the old
code as well as the new. Start each run with a small database, and give production enough memory for
the data in daily use.

**Still open.** 500 orders/s is the most this hardware can do, so small differences between runs decide
whether the burst passes. A run on a database that already held 90,000 orders had a p95 of 1.48 s.

### On Kubernetes, one database

FABRIC, 2026-12-28 (`kubernetes`): two API pods on their own 8-core servers behind Traefik, and SQL Server on
16 cores with 8 GB. Runs of 45 to 60 seconds, once each unless noted.

| Measure | Target | Result |
| --- | --- | --- |
| Availability reads, 2,000/s | p95 < 50 ms | **Pass:** 3.8 ms |
| Orders, 200/s | p95 < 300 ms | **Pass:** 67 ms |
| Orders, 500/s | p95 < 300 ms | **Fail:** median 115 to 137 ms, p95 1.6 to 4.3 s in three runs |
| Ticket scans, 200/s (refused scans) | p95 < 100 ms | **Pass:** 6 ms |
| Oversell, 5,000 tries for 1,000 units | 0 oversold | **Pass:** exactly 1,000 held |

**The 500/s failure is the disk.** Orders take about 40 ms until SQL Server writes its changed pages. The disk
then stops for about 3 seconds and the backlog takes 10 more to clear. This server's disk does about 2,700 small
writes a second, against 14,600 for the Phase 1 database server. At 200/s the same stalls also appear now and
then: one longer run had a p95 of 1.03 s.

**Repeated on faster disks** (CERN site, 11,000 to 14,000 writes a second, same day): 200/s had a p95 of 61 ms, and
500/s had 616, 170 and 244 ms in three runs. Kubernetes gives the same results as Phase 1.

**What the move to Kubernetes found:**

- A new API pod got a full share of traffic while still opening connections, and its first requests took 4 to
  21 seconds. It now opens them before it reports ready (`WarmUp`), and the first ones take at most 1.7 s.
- On an empty database, SQL Server planned the payment lookup as a read of the whole table, and kept that plan
  for 56,000 checkouts. The query now always uses its index. Every new shard starts empty.
- Traefik gives every pod an equal share by default, so a pod that falls behind keeps falling behind. It now
  picks the less busy of two.

### 1, 2 and 4 databases

CERN site, 2026-12-28: 20 events spread evenly, four API servers (8 cores each), each database on its own
machine. **Every database was limited to 4 of its 16 cores,** so that the databases and not the API servers were
the limit. 40-second runs; one per row, two for four databases.

| Databases | Most orders/s with p95 < 300 ms | Next rate tried, and its p95 | Most orders/s at any speed |
| --- | --- | --- | --- |
| 1 | 200 (176 ms) | 250 (445 ms) | 298 |
| 2 | 400 (212 ms) | 500 (3.4 s) | 591 (99% of 2 times one) |
| 4 | 800 (253 and 217 ms) | 900 (7.3 s) | 1,080 and 1,096 (91 to 92% of 4 times one) |

Afterwards all four databases were checked, after 113,434 orders: no unit oversold, no counter off, no order without
its payment.

With all 16 cores, one database did 500/s within the target and about 700/s at most. Two did 800/s within the
target, with one API server idle by mistake. Four could not be measured this way: the API servers ran out of CPU
at about 1,070/s.

**Remembering the user's status.** Every request asked the control database whether the user was still active:
three times per order, for every event. Each API instance now remembers the answer for up to 60 seconds. Four
databases, same servers, p95 of each 40-second run:

| Orders/s | Asking every time | Remembering |
| --- | --- | --- |
| 800 | 253, 217 ms | 111 ms |
| 900 | 7.3, 11.1, 6.6, 0.5 s | 141, 193, 152, 156 ms |
| 1,000 | 9.5, 10.0, 12.6 s | 240 ms, 4.8 s, 301 ms, 245 ms |

So four databases now do 900/s reliably within the target, and 1,000/s is the edge. The table of 1, 2 and 4
databases above was measured before this change.

**The most orders/s at any speed did not change:** 1,062 and about 1,120 when asked for 1,200. The control database
was therefore not what set that ceiling. The 4-core limit on the databases was: see below.

### 3, 4 and 5 API servers

Same site and day, four databases, user status remembered, one API pod per 8-core server. The fifth pod shared the
worker's server with Redis, RabbitMQ, the worker and an ingress. 40-second runs.

With the databases still limited to 4 cores, more API pods did not help: at most 1,170/s with four, 1,137/s with
six. (The sixth ran on the 4-core ingress server and filled it, so that was not a clean test.) Four times the 298/s
of one such database is 1,192/s. **With all 16 cores for each database, the API servers became the limit:**

| API servers | Most orders/s at any speed | p95 at lower rates |
| --- | --- | --- |
| 3 | 1,088 | 900/s: 103 ms |
| 4 | 1,340 and 1,292 | 1,100/s: 112 ms. 1,200/s: 411 and 121 ms |
| 5 | 1,542 and 1,591 | 1,200/s: 108 ms. 1,400/s: 119, 122 and 362 ms. 1,500/s: 164 ms |

At those maximums the API servers were 82 to 93% busy and the databases at most 43%. One 8-core API server
handles 310 to 360 orders/s flat out, and about 280 with room to spare. At that rate 10,000 orders/s needs about 36
of them. That is an extrapolation from five servers, and covers checkout only: these orders are never paid, so
webhooks and ticket issuing are not in it.

Afterwards, 972,849 orders over the four databases: no unit oversold, no counter off, no order without its payment
record. The first unpaid holds had passed their 15 minutes and their units were back on sale, as intended.

### Shared services alone, at 10,000 orders/s

Every order uses the same Redis, RabbitMQ and control database, whatever its shard. Each was loaded alone from the
four API servers for 15 seconds a run, one instance of each, with the client libraries the app uses. The load
program is not in this repository.

Counted during a normal load test, one checkout costs 4 Redis calls (3 rate-limit checks, 1 cache delete) and 1
RabbitMQ event, and a paid order sends a second event. So the shares are 40,000 calls/s and 10,000 to 20,000
events/s.

| Service | Load | p95 | p99 | Busy |
| --- | --- | --- | --- | --- |
| Redis | 20,000 calls/s | 0.3 ms | 1.8 ms | 64% of its one core |
| Redis | **40,000 calls/s** (twice) | 1.4 ms | 3.2 ms | 97 to 99% of its one core |
| Redis | 60,000 calls/s | 1.6 ms | 10 ms | 100% of its one core |
| RabbitMQ, no queue (as today) | 20,000 events/s (twice) | 0.5 ms | 3.0 and 7.4 ms | 2.7 of 8 cores |
| RabbitMQ, classic queues | 10,000 events/s (twice) | 1.6 ms | 22 and 28 ms | 5.4 of 8 cores |
| RabbitMQ, classic queues | 20,000 events/s (twice) | 34 and 69 ms | 57 and 130 ms | 7.6 of 8 cores |
| RabbitMQ, quorum queues | 10,000 events/s | 4.3 ms | 18 ms | 4.0 of 8 cores |
| RabbitMQ, quorum queues | 20,000 asked, **about 15,500 done** (twice) | over 4 s | over 4 s | 5 of 8 cores |
| Control database, user status | 10,000 reads/s | 1.1 ms | 3.7 ms | 3.9 of 16 cores |
| Control database, user status | 20,000 reads/s (twice) | 15 and 19 ms | 25 and 34 ms | 7.6 of 16 cores |
| Control database, user status | 30,000 asked, **about 24,000 done** | over 3 s | over 3 s | 11 of 16 cores |

- **Redis** carries its share on one server, with nothing to spare: it uses one core whatever the server has.
  Several Redis servers, with the keys spread over them, are needed for any margin.
- **RabbitMQ** today drops every event, because no queue exists yet. Once something reads them, one server carries
  checkouts but not paid orders too. Quorum queues were tested on one server; copies on three cost more.
- **Control database:** each API server asks once a minute for each active user. With 36 API servers, 24,000
  reads/s is reached at about 40,000 active users a minute if each one's requests reach every server. A few partner
  accounts cost almost nothing.

### Slower with fuller databases

**Orders become slow once a database no longer fits in SQL Server's memory.** Four databases, 900 orders/s in
40-second rounds, starting almost empty (2026-12-28 and 29, servers with 8 GB, of which SQL Server used 1.4 to 2.4
GB to cache data):

| Orders in each database | Data | p95 |
| --- | --- | --- |
| up to 200,000 | up to 2.6 GB | 74 to 100 ms |
| 230,000 to 290,000 | 3.0 to 3.8 GB | 118 ms to 1.8 s |
| 300,000, while the hourly cleanup ran | 3.9 GB | 42 s, 466 orders/s |
| 500,000 to 620,000, checkpoint setting changed | 6.5 to 8 GB | 0.5 to 43 s |
| emptied again | under 0.5 GB | 77 to 82 ms |

Past that point orders wait for the disk, which also holds the log every order must be written to. **All order rates
above come from databases that still fitted in memory.**

What makes it worse (the first two tested under load, the third only measured):

- **The checkpoint setting.** SQL Server's default (`TARGET_RECOVERY_TIME = 60`) writes the same pages again and
  again once memory is short: 3,700 to 5,100 writes/s on a database, against about 300 with 0. With 360,000 to
  430,000 orders, p95 was 96 ms to 1.0 s with 0 in six rounds of seven (11 s in the other), and 43 and 48 s after
  switching back. It postpones the problem and does not cure it: at 500,000 orders rounds were slow with 0 too.
- **The hourly cleanup of idempotency records.** Its query reads the whole table, on all databases at the same
  moment. With 300,000 orders it hit its 30-second limit and deleted nothing, so the table would never shrink. Run
  by hand it took 90 to 131 s and orders fell from 900 to 532/s. With an index on `(Status, CreatedAt)` the same
  work took 0.8 to 4.4 s, or 15 to 21 s the first time.
- **The size of the idempotency records.** Three per order, about 9 KB per order together, 70 to 80% of all data. At
  350 orders/s, 24 hours of them would be about 270 GB in each database (arithmetic, not measured).

What did not help: emptying the idempotency table at 630,000 orders. Data fell from 8 to 2.5 GB, but p95 stayed
at 9 to 27 s for the next six rounds. Disk reads also came from `OrderLines` and `CartItems`, which are stored in
the order of their ids and not in the order they were added.

During the longest stalls 301 of about 2 million orders were cut off between saving the order and its payment
record. That is an expected state: the buyer has no payment details, and the hold expires. No unit was oversold.

**After the changes of ADR 0018** (2026-12-29, the same servers, 900 orders/s):

| Orders in each database | p95 before | p95 after |
| --- | --- | --- |
| up to 200,000 | 74 to 100 ms | 71 to 112 ms |
| 230,000 to 290,000 | 118 ms to 1.8 s | 81 to 130 ms, one round 402 ms |
| 300,000 to 430,000 | 42 s at 300,000, with the cleanup running | 87 to 113 ms |
| 440,000 to 600,000 | 0.5 to 43 s from 500,000 | 115 to 456 ms, two rounds 0.9 and 1.3 s |
| 610,000 to 670,000 | | 0.3 to 6.1 s |

- An order takes about 7 KB instead of 13 KB.
- **With the cleanup deleting as fast as records come in** (270,000 to 410,000 orders): 97 to 271 ms in 15 rounds of
  16, and 504 ms in the other. To test this in an hour, records were kept for one hour instead of 24.
- **The log's size matters.** With 72 MB, the four databases together wrote 5,000 to 10,000 pages/s; with 4 GB,
  under 1,500.
- **Turn off Ubuntu's daily updates on test servers.** They kept the database disks busy for half an hour, and orders
  took seconds. That run was thrown away and repeated.

### Moving events while they sell

CERN site, 2026-12-30, `order-move.js`. 12 events start in one database, and the shard controller does the rest. Four API
servers, up to four databases, all 16 cores each. The first database's server also holds the reporting database.
The controller's waiting times were shortened: it looked every 10 seconds, measured over 1 minute, let an event move
again after 5 minutes, and emptied a database after 3 quiet minutes.

**Each database rated at 250 orders/s,** which makes the controller act at 175:

| Orders/s | p95 | Databases at the end | Moves finished | Longest wait for buyers |
| --- | --- | --- | --- | --- |
| 200 for 4 min | 77 ms | 2 | 2 | 1.8 s |
| 300 for 4 min | 105 ms | 2 | 4 | 2.6 s |
| 400 for 5 min | 1.0 s | 3 | 2 | 3.7 s |
| 500 for 4 min | 9.9 s | 4 | 2 of 3 | 3.4 s |

Ten of these eleven moves succeeded the first time. The other one, away from the busiest database at 500/s, took four
attempts and finished after the load had stopped.

**Rated at 400,** it acted at 280. That was too late: at 400/s p95 was 0.2, 4.1 and 5.3 s in three runs, from 450/s on it
was 9 to 52 s, and moves failed or did not finish until the load stopped.

- **No order was lost.** In four runs, 1,378,743 orders were accepted and exactly as many were in the databases
  afterwards, also after the databases were emptied again. Nothing was oversold and every counter was right.
- **Buyers waited 1.7 to 4.4 s** in every move that finished during the runs. One that would take over 5 s is undone and
  tried again.
- **The whole life of a database worked:** started, filled, emptied, backed up and restored as a test, then deleted once
  it was approved. Old copies stay for 7 days; for the test they were made to look 8 days old.
- **Emptying a second database got stuck,** without any load. After the last run, with about 300,000 orders in the first
  database, moves back to it took more and more attempts, up to 5 s each. One finished after 5.05 s, just over the limit.
  The next event failed 11 times in 80 minutes, and then the controller was stopped. Every time, the comparison
  of the two copies ran out of time. The source did its half in 0.9 s from memory. The first database had only 1 GB of
  its 2.9 GB of data in memory, although it may use 6.5. That is probably why it is slow, but it is not proven.

  **Changed since, not yet measured on a server** (2026-12-30): the copies are now compared once before the pause,
  where it may take as long as it likes, and the pause compares only what was copied after that (ADR 0024). A move
  that fails also waits twice as long before each further attempt. **The next run has to show that a move back into a
  database of this size now finishes** — and the memory question is still open, because it may also be what makes
  orders slow in a database with 370,000 of them.
- **Not measured:** how fast four databases are once the events are spread and nothing moves any more.

What the test found, none of it visible in small tests:

- Change tracking on idempotency records made all orders wait for one page: p95 10 s during a move. Without: 124 ms.
- The worker's sweep of lapsed holds changed up to 500 of them in one transaction, and kept every event's stock
  locked until the last was done. Orders waited 12 s behind it. It now does one stock pool at a time.
- With about 370,000 orders in the first database, 300 orders/s had a p95 of 61 s with the worker and 7.4 s without
  it. The sweep was part of that. What the rest is, and how it is since the fix, is not known.

## What these scripts deliberately do not do

**They do not run in CI.** A load test on a shared runner measures the runner, and a threshold
tuned until it passes there is worse than no threshold because it reads as a guarantee.

**They do not mock the payment provider at the HTTP level.** `order-commit.js` drives checkout and
stops at the payment intent, which is what "excluding the payment provider" in the §1 target means.
Driving the webhook as well would measure the fake gateway's speed and report it as the system's.
