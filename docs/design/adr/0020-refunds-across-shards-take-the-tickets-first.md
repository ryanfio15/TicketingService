# 0020. Refunds across shards take the tickets back before the money

- Status: accepted
- Date: 2026-12-29
- Deciders: maintainer

## Context

An order may have tickets in several databases (ADR 0019), but its payment is only in its own. A refund changes the
tickets, the stock and the money. In one database that is one transaction. Across databases, a process may stop
between any two of them, and somebody may be scanned at a gate meanwhile.

## Decision

1. **A refund somebody asks for starts at the order.** It is checked as before, then one `TakeBack` task per event
   is saved. Each event's database marks the tickets refunded and returns the units in one transaction.
2. **The refund is recorded with the last answer, for the tickets that really came back.** If a ticket was used in
   the meantime, all the tickets named for that event stay valid and are not paid. The rest is refunded.
3. **One refund at a time per order.** A second one answers `409 REFUND_IN_PROGRESS`. So does a refund whose last
   answer is still missing; the worker finishes it.
4. **A cancelled event starts at the event.** Its database voids the tickets, returns the units and saves a
   `RefundCancelled` task for the order's database, in one transaction. That database records the refund and sends
   it to the payment provider.
5. **An order that is paid but not yet confirmed waits.** If one of its events is cancelled then, the refund is made
   once the other events have answered.
6. **A void moves no money,** so it stays one transaction on the ticket's database. It only reads the order.

Orders for events in one database are refunded in one transaction, as before.

## Consequences

- No new tables: these are new kinds of the tasks and receipts from ADR 0019.
- The clean-up of a cancelled event can be complete while an order in a database that is down still waits for its
  money. Its tickets are void by then, and the refund counts go up when the worker gets through.
- Voiding a ticket, or cleaning up a cancelled event, needs the databases of the orders involved. If one is down, it
  has to be tried again. The worker does that by itself.
- The daily stock check finds the tickets of orders elsewhere through the receipts.

## Alternatives

- **Record the refund first, then take the tickets.** The money could be on its way for a ticket that is being used
  at the gate.
- **One refund per event.** The buyer would see several, and the API would have to return a list.
