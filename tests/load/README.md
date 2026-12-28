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

FABRIC, 2026-12-28 (`deploy/k8s`): two API pods on their own 8-core servers behind Traefik, and SQL Server on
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

**What the move to Kubernetes found:**

- A new API pod got a full share of traffic while still opening connections, and its first requests took 4 to
  21 seconds. It now opens them before it reports ready (`WarmUp`), and the first ones take at most 1.7 s.
- On an empty database, SQL Server planned the payment lookup as a read of the whole table, and kept that plan
  for 56,000 checkouts. The query now always uses its index. Every new shard starts empty.
- Traefik gives every pod an equal share by default, so a pod that falls behind keeps falling behind. It now
  picks the less busy of two.

## What these scripts deliberately do not do

**They do not run in CI.** A load test on a shared runner measures the runner, and a threshold
tuned until it passes there is worse than no threshold because it reads as a guarantee.

**They do not mock the payment provider at the HTTP level.** `order-commit.js` drives checkout and
stops at the payment intent, which is what "excluding the payment provider" in the §1 target means.
Driving the webhook as well would measure the fake gateway's speed and report it as the system's.
