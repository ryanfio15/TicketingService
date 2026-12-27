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

`SLOT_ID` in `order-commit.js` can be several ids separated by commas, to spread orders over events.

## Results

FABRIC testbed, 2026-12-27: two API servers (8 cores each) behind nginx with TLS, and SQL Server on 16
cores with 8 GB of RAM and network storage.

| Measure | Target | Result |
| --- | --- | --- |
| Availability reads, 2,000/s for 5 min | p95 < 50 ms | **Pass:** 2.8 ms, no failures |
| Orders, 200/s for 5 min | p95 < 300 ms | **Pass:** 69 ms, after the index fix the first run led to |
| Orders, 500/s for 1 min | p95 < 300 ms | **Fail:** 310 to 330/s, p95 6 to 7 s, no errors |
| Ticket scans, 200/s for 3 min (refused scans) | p95 < 100 ms | **Pass:** 4 ms |
| Oversell, 5,000 tries for 1,000 units | 0 oversold | **Pass:** exactly 1,000 held |

In the burst, requests waited inside SQL Server while its processors were about half idle. Most waited
to write to `IdempotencyRecords`, which every cart, hold and checkout writes to twice. Synced writes to
the disk took about 4 ms. Spreading orders over 20 events did not help. Neither did three other
layouts of that table, and repeat runs of one layout varied from 255 to 352 orders/s. Try it with more memory
and a faster disk before changing the design.
## What these scripts deliberately do not do

**They do not run in CI.** A load test on a shared runner measures the runner, and a threshold
tuned until it passes there is worse than no threshold because it reads as a guarantee.

**They do not mock the payment provider at the HTTP level.** `order-commit.js` drives checkout and
stops at the payment intent, which is what "excluding the payment provider" in the §1 target means.
Driving the webhook as well would measure the fake gateway's speed and report it as the system's.
