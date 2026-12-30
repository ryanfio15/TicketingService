# 0023. A database checks that it owns an event

- Status: accepted
- Date: 2026-12-29
- Deciders: maintainer

## Context

An event must be able to move to another database while it sells (design section 5). Every process remembers where
each event is, and can be wrong for a moment. After a move the old rows stay behind for some days. A sale, scan or
refund made on that old copy would be lost, or made twice.

## Decision

1. **Each database has a `SliceOwnership` table**: for each slice a state and an epoch that goes up with every move.
   `Owned` and `Closing` may be written, `Frozen` may only be read, `Arriving` and `Moved` are not there at all. Slice 1,
   everything created before Phase 2, has no row and cannot move.
2. **Every write checks that row and keeps a shared lock on it** until its transaction ends. Freezing a slice changes
   the row, so it waits for running writes, and later writes are refused. EF Core's saves get the check from an
   interceptor, in front of their first statement. Hand-written SQL contains it.
3. **A row filter (SQL Server row-level security) hides slices that are arriving or have moved away** from every
   query. A condition in each query and job would work too, until one is forgotten.
4. **Routing asks the database whether it still owns the slice**, at most four times a second per slice and process.
   While the slice is closing or frozen, requests wait, up to 10 seconds. A request that was already running when the
   freeze began and is refused gets `503 EVENT_MOVING` with `Retry-After`.
5. **Rows that no event id identifies get a `SliceId` column**: audit entries, outbox and inbox messages, idempotency
   records, task receipts, scans and webhook deliveries. They move with the event. `SliceMap` lists every table, and a
   test fails when a new one is missing.

## Consequences

- The lock is an ordinary row lock, not `sp_getapplock` as the design said. It does the lock and the check in one step.
- Sweeps over all events (expired holds, allotments) pause on a database while one of its events is frozen.
- Marking a message as sent is not checked, so during a move a message can be sent twice. Receivers already have to
  expect that.
- Measured on a laptop with 12 buyers at once: the row filter costs nothing noticeable, the check between 0 and 10% of
  the sales rate. As a separate statement it cost about 15%.
- The row filter can change how SQL Server reads a table. The reporting copy began to read whole tables and to wait for
  everybody writing to them, until its queries were told to use the index.
- While an event stays frozen, because the program moving it was killed, that database's sweeps wait too.
- With one database there are no rows to check and no interceptor.
- Rows with a `SliceId` that were written to a second or third database before this change are marked as slice 1 and
  stay where they are. No such installation is in use.

## Alternatives

- **Database triggers.** They cannot be forgotten either, but run for every row, and EF Core needs slower statements
  for tables with triggers.
- **Trust the directory and restart every process after a move.** A process that misses it sells from the old copy.
