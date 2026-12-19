# ADR 0005: Tax calculation behind a port, with a tax service as the Phase 1 target

- **Status:** Proposed — approach and failure policy decided; provider still open
- **Amended:** 2026-12-19 — decision 4 settled (fall back, flag for review)
- **Date:** 2026-12-19
- **Milestone:** M3 (pricing stage 7)
- **Spec:** `docs/design/phase1.md` sections 7 and 14

## Context

Spec section 14 lists as an open question: "How far tax handling goes in Phase 1: flat configured
rates, or a tax-service integration." The maintainer answered on 2026-12-19: **a tax-service
integration**.

**This contradicts the spec, and the contradiction is recorded rather than resolved silently.**
Spec section 7, stage 7 states: "Phase 1 uses configured rates; a tax-service integration fits
behind the same stage later." So the architecture section already assumed the narrower answer
while section 14 still presented it as open. CLAUDE.md requires that a code/spec disagreement be
raised rather than decided unilaterally; this is a spec-internal disagreement, settled by the
maintainer in favour of the integration. Spec section 7 should be amended to match — that edit is
the maintainer's to make.

The two readings are closer than they look, because section 7's own wording identifies what
matters: the integration "fits behind the same stage". Stage 7 is a boundary either way. What
actually differs is which implementation sits behind it in Phase 1, and that is what the
maintainer's answer settles.

## Decision

### 1. Stage 7 calls an `ITaxCalculator` port, never a vendor SDK

The pricing engine depends on an Application-layer port that takes the line breakdown, the
venue's jurisdiction and the sale date, and returns tax lines. The vendor adapter lives in
Infrastructure like every other outbound dependency. The engine stays unit-testable with no
network, which the spec's rounding and reconciliation rules require: stage 7's output feeds
"the order total is the sum of the rounded lines, so totals always reconcile to the cent".

### 2. The tax service is the Phase 1 target; configured rates remain as a working adapter

A second adapter reads flat per-jurisdiction rates from configuration. It is not a stub and not a
placeholder — it is the fallback described in decision 4, the adapter the unit tests and the
`FakePaymentGateway`-style test runs use, and what a deployment without tax-service credentials
runs on. Both adapters ship; the configured one is not thrown away when the integration lands.

### 3. Tax is calculated at quote and frozen at checkout

Invariant 4 freezes prices on `OrderLine` at checkout and requires refunds to use the frozen
breakdown. Tax is part of that breakdown, so the authoritative call happens once, at checkout,
and the result is persisted. A quote may show a tax estimate from the same port, but a quote is
not a promise and the checkout call is the one that counts. A later rate change must never
retroactively alter a completed order's breakdown.

### 4. A tax-service outage falls back to configured rates and flags the order for review

**Decided 2026-12-19.** When the tax service is unreachable, checkout prices the order from the
configured rates, records `TaxSource.ConfiguredRateFallback` on it, and parks the order in a
review state rather than completing it. The alternatives — refusing the sale outright, or falling
back silently — were rejected: the first turns a vendor outage into lost revenue, the second
charges a possibly wrong amount with nothing recording that it needs checking.

The adapter is wrapped in `Microsoft.Extensions.Http.Resilience` with a timeout and circuit
breaker, so an unreachable service fails fast rather than holding the checkout open.

Two consequences follow that the implementation has to handle explicitly.

**The inventory hold cannot be what holds the order.** A hold is a ten-minute device with a sweep
behind it that expires lapsed holds every fifteen seconds across all tenants (spec section 6).
Review is a human-timescale activity. Leaving the units in a hold would have the sweep reclaim
them while the buyer's payment stood, producing a paid order with no inventory — the worst
available outcome. So the hold converts normally, moving the units from `Held` to `Sold`, and what
is "on hold" is the **order's progress**, not its inventory. The units are genuinely gone, which is
correct: the seat is sold whatever the tax figure turns out to be.

**The charged amount may be wrong, so there must be a correction path.** The buyer is charged at
the fallback rate. If review finds the true rate differs, the difference is settled by an
adjustment — a supplementary charge or a partial refund against the frozen breakdown — never by
editing the order's stored tax, which invariant 4 forbids.

**A flagged order still issues its tickets** (decided 2026-12-19). The review is a *finance*
review, not a fulfilment hold. Withholding tickets would mean a tax-service outage during a busy
on-sale parks every order and no buyer gets in, converting a vendor's outage into a
customer-facing one — the failure mode this codebase deliberately avoided for the Redis
availability cache. A tax discrepancy is a compliance matter measured in a few percent; the buyer
has paid and should not be punished for a vendor's bad day.

So "parked for review" means exactly one thing: the order carries a flag that a reconciliation
report selects on. It is not a fulfilment state, it does not gate issuance, and it does not gate
redemption.

### 5. The provider is not chosen yet, and no package is added until it is

CLAUDE.md requires approval before adding a package. Avalara, TaxJar and Stripe Tax all differ in
whether they expect to own the transaction record, which affects whether they can be called from
behind a pure calculation port at all. Choosing before that is understood would be guesswork.

## Consequences

**Good.** M3 is unblocked: the pricing engine can be built, tested and completed against the port
and the configured-rate adapter, without the vendor decision. Stage 7 is the only place that
changes when the adapter lands.

**Bad.** Phase 1 now carries an outbound dependency in the checkout path that the spec's
architecture section did not plan for, with the latency and failure-mode cost that implies.
Checkout gains a failure case that spec section 9 does not enumerate, so section 9's test matrix
grows. Tax lines must carry their provenance, which is an extra column and an extra report. The
review state and its correction path are new order machinery that exists solely to absorb a
vendor's bad day, and an outage during a busy on-sale will park a large number of orders at once
— so the review queue has to be something an operator can clear in bulk, not one at a time.

**Open, for the maintainer:**

1. Which provider (decision 5). No package is added until this is answered.
2. Spec section 7's "Phase 1 uses configured rates" should be amended to match this decision.
