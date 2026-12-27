# 0016. Idempotency records are split into 16 partitions

- Status: accepted
- Date: 2026-12-27
- Deciders: maintainer

## Context

Every cart, hold and checkout writes to `IdempotencyRecords` twice. The table is clustered on an
increasing number (ADR 0001), so every new row goes on the same last page. In the load test at 500
orders a second, requests spent most of their database waiting time queueing for that page, while
the processors were about half idle.

## Decision

The table has a computed `Bucket` column, `Sequence % 16`, and is partitioned on it. New rows go to 16
last pages in turn. The unique index on `(ClientId, Key)` is not partitioned, so a key is still
claimed exactly once.

Alternatives:

- **Sharding the database.** Carts can span events, so checkout, refunds and reports would all have
  to work across databases.
- **Keeping the records in Redis.** Takes the writes out of SQL Server, but a lost Redis would forget
  which requests had already run. Worth another look if the partitions stop being enough.
- **`OPTIMIZE_FOR_SEQUENTIAL_KEY`, or storing the response outside the row.** Measured, with little or
  no gain.

## Consequences

- EF Core cannot describe partitions, so its model still shows an ordinary index. A migration that
  rebuilds the clustered index has to keep the partitions. A test checks that there are 16.
- The migration rebuilds the table's indexes, which blocks carts and checkouts while it runs. Run it
  when sales are quiet.