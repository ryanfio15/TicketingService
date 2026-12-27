# 0009. Sales rollups are recomputed from source, not incremented from events

- Status: accepted
- Date: 2026-12-22
- Deciders: maintainer

## Context

Spec section 12.7 says reports read from summary tables rather than transactional ones, and
describes how those summaries are maintained:

> The worker consumes order, refund and redemption events and updates daily rollups, so a report
> never slows down checkout.

and, in section 13's job table:

> Report rollups — On events, plus a nightly rebuild

So the spec asks for two mechanisms: an incremental update driven by events, and a nightly
rebuild. Both maintain the same rows.

Three things make that pairing worse than it looks here:

- **Delivery is at-least-once.** The outbox guarantees an event exists if and only if its change
  committed, and the worker publishes it at least once; consumers deduplicate through the inbox.
  An increment applied twice overstates revenue, and an increment missed understates it. The
  inbox prevents the first only if every rollup consumer remembers to use it.
- **Drift is silent and compounds.** A wrong counter looks exactly like a right one. Nothing in a
  sales figure says "this is 40 units short", and the error persists in every report drawn from
  that row until the nightly rebuild happens to correct it — at which point a figure somebody
  already acted on changes with no explanation.
- **Refunds and voids land against the day of the sale**, not the day they were actioned. An
  increment therefore has to find and adjust a *past* day's row, and get the apportioning right
  across an order line's units. The subtraction is where the arithmetic is hardest and where a
  missed event is least likely to be noticed.

The nightly rebuild has to exist regardless, because it is the only thing that can repair a long
outage or a restored backup.

## Decision

**Keep only the rebuild.** `RebuildSalesRollupsAsync` deletes and rewrites a span of venue-local
days from the order tables in one transaction, and the worker runs it on a short interval (three
days by default) with a longer nightly pass (ninety days).

There is no event-driven increment and no `InboxMessage` handling for reporting.

Consequences accepted deliberately:

- **A report is as fresh as the last pass, not as fresh as the last order.** With a 60-second
  interval a figure is at most a minute behind. `ReportResponse.computedAt` carries the staleness
  so a reader can see it, because a figure that is merely stale must not look like one that is
  wrong.
- **Each pass costs more than an increment.** It aggregates a few days of order lines per
  organization rather than adjusting one row. Only organizations with recent confirmed orders are
  touched, and the grain is indexed on `(OrganizationId, Day)`, which is also the span the delete
  uses — one index serves both the read and the rewrite.

## Why not the spec's arrangement

The incremental path is faster per event and permanently wrong the first time one is missed or
applied twice. Keeping both mechanisms means keeping two ways to produce the same number, and the
failure mode is that they disagree — which is discovered when somebody reconciles a quarter, not
when the bug is introduced.

Removing the increment removes that entire class of defect. Every pass becomes idempotent: running
it twice leaves the same rows, an overlap between the short and nightly passes is free, and a
restarted worker cannot inflate anybody's takings. `ReportingFlowTests` rebuilds three times and
asserts the figures did not move, which is a property an incremental design cannot offer.

It also means the correction path is the *only* path. In the spec's arrangement the rebuild is
exercised once a night in production and essentially never in development, so the code that fixes
drift is the code least likely to work — and it is needed precisely when something has already
gone wrong.

## Consequences for the spec

Spec section 12.7's "the worker consumes order, refund and redemption events and updates daily
rollups" and section 13's "on events, plus a nightly rebuild" no longer describe what is built.
Both should be amended to "the worker recomputes recent days, with a longer nightly pass". Flagged
to the maintainer rather than edited: the spec is the maintainer's document.

The requirement the sentence exists to serve — "so a report never slows down checkout" — is
unchanged and still met, because reports read the rollup table either way.

## Limitations

- **Redemption and refund reports are not rolled up at all.** They read from source. Refunds and
  voids need the reason and the actor on each row, which a daily total cannot carry, and the
  volume is a rounding error next to sales. If redemption reporting ever becomes a hot path it
  gets the same treatment as sales.
- ~~A single time zone per organization.~~ **Fixed 2026-12-27.** Each venue's sales fall on that
  venue's own days, and reports accept a `venueId`.
- ~~Discounts, fees and tax are stored as zero.~~ **Fixed 2026-12-27.** They are read from each line's
  frozen breakdown, and gross is worked back from net, so gross - discounts + fees + tax is always
  exactly net. Gross used to include discounts, fees and tax, so it reads differently now. A line added
  by an exchange has no breakdown and counts entirely as gross.
- ~~Exchanged orders count twice.~~ **Fixed 2026-12-27**, as the maintainer decided. The surrendered
  tickets come off the line they were sold on, and the replacement counts at its own price plus any
  exchange fee, so the order's lines add up to its total. All of it stays on the day of the original
  sale, as refunds do.
