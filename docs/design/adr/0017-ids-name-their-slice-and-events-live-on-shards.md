# 0017. IDs name their slice, and an event's catalogue lives on its shard

- Status: accepted
- Date: 2026-12-28
- Deciders: maintainer

## Context

`docs/design/phase2-scale-out.md` splits the data over several SQL Server databases. Its first step is
routing: finding the right database from an ID. Building it turned up four places where the design did
not fit the code.

## Decision

New IDs are UUID version 8 and carry a 32-bit slice number (`RoutedId`). A product gets a new slice on the
shard with the fewest, and everything made for it afterwards takes its slice from the ID it belongs to. A
request works on one database at a time; every endpoint declares how that database is found (`[DataOn]`).

Four things differ from the design as first written:

1. **An event's products, slots, ticket types and prices live only on its shard**, not in the control
   database with a copy on the shard. Creating a slot and its stock is one transaction, and so is using a
   promo code and counting it. Splitting them would need messages between databases for no gain.
   Lists of products therefore ask every shard.
2. **Venues, channels and partners are copied to every shard,** straight after each edit and again every
   minute by the worker. Signing keys are not copied: each shard makes its own for each organization, and a
   ticket is always checked on the shard that signed it.
3. **A typed ticket code is looked up on every shard.** Scanned barcodes already contain the ticket ID and
   go straight to one. Putting the slice in the short code would make it longer to type, for a rare case.
4. **No `SliceId` column yet.** Nothing reads it until slices can move (step 5), and the ID already holds it.

## Consequences

- With one database nothing is routed, and IDs made before this change belong to slice 1, the first
  database.
- A cart should be opened with the slot it is for (`slotId`). Without it, the cart and its order live in the
  first database.
- Carts could not mix events on different shards at first, nor could tickets be exchanged between them. Both
  are possible since [ADR 0019](0019-orders-across-shards-are-finished-by-tasks.md) and
  [ADR 0022](0022-exchanges-across-shards-take-the-new-units-first.md).
- Lists and reports asked all shards and failed if one was down. Since
  [ADR 0021](0021-lists-and-reports-read-a-copy-of-every-shard.md) they read a copy.
- An idempotency key is only remembered on the shard of the request it was used for. Reusing one for a
  different event on another shard is not noticed.
- A shard that cannot be reached during an edit may use the old venue, channel or partner for up to a
  minute after it is back.
- Slices must not move until step 5 adds the ownership check: each process remembers where a slice is.
- A slice number is used up even if creating the product then fails. This only affects balance.
