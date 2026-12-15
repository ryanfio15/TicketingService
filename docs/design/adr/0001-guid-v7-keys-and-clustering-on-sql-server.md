# ADR 0001: GUIDv7 keys with a separate clustering key on SQL Server

- **Status:** Accepted
- **Date:** 2026-12-15
- **Milestone:** M1, step 4 (first migration)

## Context

CLAUDE.md and `docs/design/phase1.md` §3 specify `Guid.CreateVersion7()` for all identifiers,
with this rationale:

> They are time-ordered, so inserts don't fragment the clustered index, and they aren't
> guessable like integers.

The second half is correct. The first half does not hold on SQL Server, which is the database
CLAUDE.md pins.

GUIDv7 (RFC 9562) stores a 48-bit big-endian Unix millisecond timestamp in the **first** six
bytes. SQL Server's `uniqueidentifier` comparison does not read bytes left to right: it orders
by the **last** six bytes (the node field) first, then bytes 8–9, 6–7, 4–5, and finally 0–3.
The timestamp is therefore the *least* significant part of the sort.

Verified against the SQL Server 2022 container in `docker-compose.yml`:

```sql
SELECT CASE WHEN CAST('00000000-0000-0000-0000-000000000001' AS uniqueidentifier)
               > CAST('ffffffff-ffff-ffff-ffff-000000000000' AS uniqueidentifier)
            THEN 'LAST 6 BYTES DOMINATE' ELSE 'FIRST BYTES DOMINATE' END;
-- LAST 6 BYTES DOMINATE
```

A clustered index on a v7 GUID primary key therefore produces effectively random insert
positions and page splits, exactly as a v4 GUID would. This is not academic: spec §1 targets
10 million `Ticket` rows, 200 order commits/s sustained with 500/s burst, and a p95 order
commit under 300 ms.

Note that the same is not true of PostgreSQL, whose btree compares `uuid` values left to
right, so v7 is genuinely sequential there.

## Decision

Keep `Guid.CreateVersion7()` as the identity of every entity and as the primary key. The IDs
are correct for this system: they are generated client-side, which the outbox and the
checkout saga rely on, and they are not guessable, which matters because spec §5 returns 404
rather than 403 so IDs cannot be probed.

Change only the **clustering**:

- **High-volume, insert-heavy tables** get a `BIGINT IDENTITY` column named `Sequence`, which
  carries the `CLUSTERED` index. The GUID primary key is declared `NONCLUSTERED`.
  In M1 this is `AuditEntry`, `OutboxMessage` and `IdempotencyRecord`. From M4/M5 it also
  covers `Order`, `OrderLine`, `Payment`, `Ticket` and `Redemption`.
- **Low-volume configuration tables** keep an ordinary clustered GUID primary key, because
  fragmentation across hundreds or thousands of rows is not worth an extra column.
  In M1 this is `Organization` and `Venue`. Later: `Product`, `TicketType`, `PriceRule`,
  `Channel`, `Partner`, `Venue`.

`Sequence` is a storage detail. It is never exposed in an API response, never used as a
foreign key, and never appears in a DTO. Cursor pagination continues to encode the GUID.

## Consequences

**Good**

- Inserts on the hot tables append to the end of the clustered index, so no page splits from
  key order, and the narrow 8-byte clustering key keeps every nonclustered index smaller
  (SQL Server carries the clustering key in each nonclustered index row).
- External identifiers are unchanged, so nothing about the API contract, logs or the spec's
  §4 surface moves.
- `Sequence` gives report rollups and the outbox dispatcher a cheap monotonic ordering, which
  is useful in its own right.

**Bad**

- An extra 8-byte column on the affected tables, and a second index to maintain.
- Two table shapes to remember. Mitigated by putting the choice in one place: an
  `EntityTypeConfiguration` base class per shape, so a new entity picks a shape rather than
  hand-rolling the mapping.
- Lookups by primary key take one extra logical read, going through the nonclustered index to
  the clustered key. Irrelevant next to the write-path saving on these tables.

**Follow-up**

- The clustering claim in CLAUDE.md and spec §3 should be reworded; as written it is
  misleading for the pinned database. Flagged to the maintainer.
- If the open question in spec §14 is ever resolved toward PostgreSQL, this ADR should be
  revisited: on Postgres the `Sequence` column buys nothing and should be dropped.

## Alternatives considered

- **Byte-swap GUIDs on storage** so SQL Server's comparison matches time order. Rejected: it
  needs a value converter on every ID, and the bytes in the database no longer match the IDs
  in logs, API responses and support tickets, which is a bad trade for a diagnostics-heavy
  system.
- **`NEWSEQUENTIALID()`** server-side keys. Rejected: IDs must be known before insert for the
  outbox and the payment saga, and the values leak MAC address and creation order.
- **Accept fragmentation**, with a lower `FILLFACTOR` and scheduled index maintenance.
  Rejected for the hot tables at the stated scale, though it is exactly the right answer for
  the low-volume tables, which is why they keep a clustered GUID PK.
