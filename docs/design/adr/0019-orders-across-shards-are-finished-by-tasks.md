# 0019. Orders across shards are finished by tasks, not by one transaction

- Status: accepted
- Date: 2026-12-29
- Deciders: maintainer

## Context

A cart may hold events that are in different databases. They cannot share a transaction, so a process that stops
half-way could leave a paid order with only some of its tickets. The design (`phase2-scale-out.md` section 7)
proposed sending the steps through the outbox and RabbitMQ. Nothing in this system reads from RabbitMQ yet: it only
publishes for others.

## Decision

1. **The order's database keeps a list of what is left to do.** When the order is paid, one row in `ShardTasks` per
   event is saved in the same transaction as the payment.
2. **Each event's database does its part in one transaction:** convert the holds, issue the tickets, and save a row
   in `ShardTaskReceipts` with the task's ID as its key. A repeated task finds the receipt and gets the same answer.
3. **The process that saved the tasks carries them out directly,** without RabbitMQ. The worker looks every two
   seconds for tasks nobody finished, waiting up to a minute between attempts.
4. **The order is confirmed with the last answer,** in the transaction that closes its tasks. Until then it is
   `PendingPayment`.
5. **An event is sold completely or not at all.** If any of its holds is gone, its other holds go back on sale and
   its lines are refunded. The rest of the order stands. If every event is gone, the order ends
   `RefundedUnavailable`, as in Phase 1.
6. **A hold counts if it had not expired when the order was paid,** so a database that was down for a few minutes
   does not cost the buyer the tickets, unless the cleanup of expired holds gets there first.

An order for events in one database does not use any of this. It is still confirmed in one transaction.

## Consequences

- Both tables are new in every database. They only grow with orders across databases, and are never deleted.
- If a database is down, its orders stay pending and the money is kept until it is back.
- A basket can now be priced for several events, also in one database. Before, such a cart could be filled but
  not checked out.
- When a limited promo code runs out during checkout, the uses already taken for that order are given back.

## Alternatives

- **Steps through RabbitMQ.** The same tables would still be needed, plus a consumer, and a sale would also wait
  for RabbitMQ.
- **Distributed transactions.** They hold locks in all databases until the slowest answers, and need MSDTC.
