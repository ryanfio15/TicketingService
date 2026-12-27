# 0015. A refund can draw on several payments

- **Status:** Accepted
- **Date:** 2026-12-27
- **Spec:** sections 9 and 11

## Context

An exchange into a dearer ticket is paid for with a second payment. A provider returns no more on a
payment than was taken on it, so refunding that ticket against the original sale alone was refused.

Money also comes back outside a normal refund, when a payment arrives after the held units are gone.
That left no refund record, so the daily reconciliation reported it as unknown.

## Decision

- A refund records which payments it draws on, how much from each, and when each part was returned
  (`RefundPayments`). It takes from the original sale first, then from top-ups, oldest first.
- The split is committed before the provider is called. A retry asks for the same amounts under the
  same keys and skips the parts already returned.
- If a part is refused, the refund is `Failed` and goes to finance, and the parts already returned stay
  recorded.
- Reconciliation compares these parts with the provider, not whole refunds.
- A payment that arrives too late is returned in full and gets a refund record, for orders and for
  exchange top-ups. A late top-up also cancels the exchange, and the buyer keeps the original ticket.

## Consequences

- `RefundSettlement` is the only place that asks the provider to return money.
- Refunds made before this change are filled in by the migration, all against the original sale.
- A refund larger than everything still unreturned on the order is refused without calling the provider.
