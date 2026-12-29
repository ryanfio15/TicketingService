# 0018. Keep databases fast when they outgrow their memory

- Status: proposed
- Date: 2026-12-29
- Deciders: maintainer

## Context

In the load tests, orders became slow once a database no longer fitted in SQL Server's memory: with 250,000 or
more orders in each database, p95 went from about 80 ms to between 1 and 40 seconds (`tests/load/README.md`, "Slower
with fuller databases"). From then on every page an order touches may have to come from the disk, so what counts is
how many different pages one order touches, and how often they are written.

## Decision

1. **Order lines and cart items are stored in the order they are added,** like every other busy table. ADR 0001
   already said so for order lines, but the code never did it.
2. **Idempotency records are smaller.** The response is stored as gzip, and the table and its unique index are
   compressed by SQL Server.
3. **The cleanup of idempotency records looks up what it deletes,** with an index on `(Status, CreatedAt)` and one
   statement for each status. It deletes a little every two seconds, at most 2,000 records a second from each
   database, and locks only those rows. Before, it read the whole table once an hour, and could delete 25,000 while
   350 orders/s add 3.8 million.
4. **`TARGET_RECOVERY_TIME` is 0:** changed pages are written about once a minute. The default writes the same busy
   pages again and again.
5. **Each database on Kubernetes gets a 4 GB log.** Without log backups SQL Server also writes all changed pages
   whenever the log is 70% full. With the log at its usual 72 MB that was every few seconds.

The first version of the cleanup deleted once a minute. Orders then waited for the disk and for locked pages: p95
passed 1 s in 7 of 16 rounds. Deleting steadily, the slowest of the same 16 rounds was 504 ms.

## Consequences

- The migration rebuilds three busy tables and replaces a column, so the API and the worker must be stopped while
  it runs. The old version cannot read the new column. It took about 40 s with 37,000 orders in a database.
- It moves the limit and does not remove it: from about 600,000 orders in each database, orders become slow again.
  Old data still has to leave the database, or the servers need more memory.
- After a crash, a database may take longer to start, because up to about a minute of changes is applied again.
- Stored responses are no longer readable with a plain `SELECT`; `DECOMPRESS` shows them.
- Two indexes on random ids still grow with the data: `UX_IdempotencyRecords_Client_Key` and each table's primary
  key.
