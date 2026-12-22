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

## What these scripts deliberately do not do

**They do not pass yet, and have not been run.** Spec §14's criterion is that they *meet* the
targets with two instances; writing them is the part that can be done without a deployment, and
the run itself needs a host, a load balancer and a database sized for it. Recorded as outstanding
in `docs/progress.md` rather than implied as done — the M4 Stripe run is the precedent here, where
walking the thing by hand found three defects a green suite had declared correct.

**They do not run in CI.** A load test on a shared runner measures the runner, and a threshold
tuned until it passes there is worse than no threshold because it reads as a guarantee.

**They do not mock the payment provider at the HTTP level.** `order-commit.js` drives checkout and
stops at the payment intent, which is what "excluding the payment provider" in the §1 target means.
Driving the webhook as well would measure the fake gateway's speed and report it as the system's.
