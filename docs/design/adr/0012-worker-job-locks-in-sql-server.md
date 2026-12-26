# 0012. Worker jobs take a SQL Server application lock

- Status: accepted
- Date: 2026-12-26
- Deciders: maintainer

## Context

Spec section 13 lets the worker run as several instances and requires a lock per job, "`sp_getapplock`
or a Redis lock". It was never built. Two workers, including the overlap in a rolling deployment,
could deliver webhooks twice, return a cancelled slot's units twice and double-count report rollups.

## Decision

`sp_getapplock`, owned by the session, exclusive, and never waiting.

SQL Server rather than Redis because it is the one dependency the jobs cannot run without, so the lock
adds no new way to fail. A session lock also needs no expiry: if the worker dies, the session ends and
the lock goes with it. A Redis lock needs a time limit, which is either too short for a slow pass or
too long after a crash.

All jobs derive from `LockedJobService`, which owns the timer loop and takes the lock before each
pass. A job supplies only its interval and one pass, so a new one cannot forget the lock. An instance
that finds the lock taken skips that pass and tries again on its next tick.

## Consequences

- Several workers can run, and a rolling deployment may overlap them. **The first deployment of this
  change is the exception:** the version it replaces takes no locks, so stop the old worker first.
- More workers add availability, not throughput. Each job still runs in one place at a time; different
  jobs may run on different instances.
- Each running job holds one extra database connection.
- If the lock's connection drops in the middle of a pass, the lock is released while that pass is
  still running, and another instance can start the same job. The window is one pass, and the
  safeguards beneath still apply: conditional SQL, row versions, unique indexes and provider
  idempotency keys. It is not a guarantee against a duplicate event or webhook, which consumers must
  tolerate anyway.
- The once-a-day passes remember in memory that they have run, so each instance runs them once.
  They recompute rather than accumulate, so this costs time and nothing else.
