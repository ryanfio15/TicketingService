# 0022. Exchanges across shards take the new units first

- Status: accepted
- Date: 2026-12-29
- Deciders: maintainer

## Context

An exchange gives up old tickets, issues new ones, and changes the order. With events in several databases these
can be in three of them (ADR 0017). Two things can go wrong half-way: the new units can be gone, and the old ticket
can be used at a gate. The buyer must never end up with both tickets, or with neither.

## Decision

1. **Three steps, one after another,** each one transaction with a receipt, as in ADR 0019:
   1. `TakeUnits`: the new event's database turns the hold into a sale. No ticket is issued yet.
   2. `GiveUpTickets`: the old event's database marks the tickets exchanged and puts their units back on sale.
   3. `IssueReplacements`: the new event's database issues the tickets.

   Then the order's database adds the line, marks the exchange applied and records any refund, in one transaction.
2. **Only the first two steps can be refused.** If the units are gone, nothing has happened yet. If an old ticket was
   used meanwhile, `ReturnUnits` puts the new units back on sale; nobody had a ticket for them. In both cases the
   buyer keeps the old tickets and gets a top-up back.
3. **There is exactly one open step per exchange.** Saving the next one also changes the exchange's row, so of two
   processes only one can go on. The worker continues what was interrupted; the caller gets
   `409 EXCHANGE_IN_PROGRESS`.
4. **The ids of the new tickets and of their order line are chosen before the first step.** The order can be updated
   at the end without asking the other database again.
5. **One event at a time.** If the tickets given up are for events in different databases, the exchange answers
   `422 EXCHANGE_ONE_EVENT_AT_A_TIME`. Otherwise one could be taken back and another refused, for one agreed price.
6. **Until the order has the new line, its price is not known elsewhere.** A void or another exchange of such a
   ticket answers `409 EXCHANGE_IN_PROGRESS`, and the refund for a cancelled event waits.

An exchange within one database still uses the code it had, in one request.

**Carts may now mix events from different databases.** The hold is placed in the event's database, the cart line in
the cart's. The order lives with the event the cart was opened for.

## Consequences

- No new tables: these are new kinds of the tasks and receipts from ADR 0019. No migration.
- For a moment the buyer has neither ticket: between steps 2 and 3. If the new event's database goes down exactly
  then, that lasts until it is back.
- `409 CART_SLOT_ELSEWHERE` and `409 EXCHANGE_TARGET_ELSEWHERE` no longer exist.
- If a database is down when a line is removed from a cart, its units stay held until the hold expires.
- A cart opened without a `slotId` lives in the first database, so its order takes the slower path even for one
  event, unless that event is there too.

## Alternatives

- **Issue the new tickets first, then take the old ones back.** Both would be valid for a moment, and the new one
  might be used before it had to be withdrawn.
- **Refund and buy again.** The buyer could lose the new seat in between, and pays the refund fee.
