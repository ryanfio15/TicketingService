# Progress

Current state of Phase 1. Updated at the end of every work session (CLAUDE.md).
Spec: `docs/design/phase1.md`.

## Current milestone

**M5 Tickets and after-sale** — all 8 slices implemented. Issuance, signed barcodes, online
redemption, refunds, voids, exchanges, the offline manifest and batch upload, and slot
cancellation. The exit criterion — buy, scan once, reject the second scan, refund or exchange
before use — has a passing test for every step.

**M4 Orders and payments** — **complete 2026-12-21.** Both exit criteria met: every spec section 9
failure row has a passing test, and an end-to-end purchase ran against live Stripe test mode.
Getting that second one to pass took fixing three critical defects the suite had declared correct
(see below).

### M5 progress

- [x] **Ticket aggregate and issuance.** One row per admission unit, 128-bit Base32 code from
      `RandomNumberGenerator`. Issued inside the confirming transaction (spec section 9 step 6),
      on **all three** paths that can confirm an order: the webhook, the zero-total checkout path
      and the reconciler. The M4 note saying issuance would hang off `order.confirmed` was wrong
      and has been corrected — an event-driven arrangement would leave a window where a buyer
      holds a confirmed order with nothing to scan.

      Found and fixed a live M4 defect while testing it: the inbox deduplicates a *retry* of one
      event, but two distinct success events for the same intent both reached the handler, where
      the second saw the holds already `Converted`, read that as "the units are gone", and called
      the gateway to **refund a healthy confirmed sale**. Money moved before
      `MarkRefundedUnavailable` then failed on a `Confirmed` order. `ApplySucceeded` now
      short-circuits on an order already confirmed.

- [x] **Signed barcodes (ADR 0008).** Per-organization ECDSA P-256 keys, private half wrapped
      with AES-GCM under `Signing:MasterKey` from configuration, generated lazily on first use so
      no organization needs a migration. The payload is 52 bytes of binary rather than JSON,
      because QR density is what decides whether a gate can read a cracked phone screen. A
      `KeyId` in the payload makes rotation possible without invalidating issued tickets.
      `GET /tickets/{id}/barcode` negotiates between the token as JSON and a QR PNG (QRCoder,
      MIT, no native dependencies).

      Verification is the part that earns its tests: a tampered payload, a signature from another
      organization's key presented under this one's key id, an unknown key id, and six kinds of
      rubbish are all rejected, none of them by throwing.

- [x] **Online redemption (invariant 2).** One guarded `UPDATE` decides and writes together, so
      two gates scanning the same ticket cannot both admit — a read-then-write cannot promise that
      at any isolation level short of serialisable, because both reads see `RedemptionCount = 0`.
      Proven against real SQL Server: 1,000 parallel scans admit exactly once with the counter
      landing on 1; 50 parallel scans of a three-entry pass admit exactly three, which is the
      off-by-one a single-entry test cannot catch; a scan at another venue admits nobody **and
      leaves the counter untouched**, so a wrong-gate scan cannot spend an entry the holder still
      needs.

      The admitting statement stays deliberately narrow and a second query explains refusals.
      Anything added to the first statement is another way for it to be wrong under contention,
      and the explain path runs only when nobody is getting in anyway. `Explain` falls through to
      `AlreadyRedeemed` when every condition now holds, which means another scan won the race
      between the update and the lookup — honest, because somebody *was* admitted, just not this
      scan.

      Every scan writes a `Redemption` row, rejections included, because the rejections are what a
      gate report is made of. Rows for codes that matched nothing carry `Guid.Empty` for the
      tenant, so `Redemptions` is deliberately not tenant-filtered; reads for one organization
      filter explicitly.

      **The venue guard needed a decision the spec assumes away.** Spec section 10's statement
      scopes on `@DeviceVenueId`, but nothing mapped a device to a venue: `GateStaff` tokens
      carried an organization only. Gate tokens now carry `venue_id` and the statement binds from
      the claim, never the request body — a scanner that could assert its own venue would defeat
      the guard entirely. A token with no venue is refused outright (`403
      TICKET_GATE_VENUE_REQUIRED`) rather than admitted without the check.

      That claim names a fixed venue in the development realm, so `DbSeeder` now provisions it,
      pinned exactly as the organization id already is. It also **converges** rather than stopping
      when the organization exists, because a database seeded before this change would otherwise
      have the organization, no venue, and every scan answering `WrongVenue` on a machine that
      looks correctly seeded.

- [x] **Refunds against the frozen breakdown (invariant 4).** Three steps in the order spec
      section 11 gives them, and the order is the point: the tickets are invalidated and the
      refund row written in one transaction *before* the provider is called. A crash in between
      leaves a `Pending` refund that retries under the same idempotency key — the refund's own id
      — rather than a valid admission for money already returned. A line of four at 25.00 refunds
      25.00 a ticket even if the product now sells at 30.00, because the amount comes from
      `OrderLine.UnitPrice` and never from the pricing engine.

      Per-product policy: `RefundCutoffHours` (null is "no cutoff", which is not the same as zero)
      and `RefundFee`. Authority is a port, `IRefundAuthority`, implemented in the API where roles
      are known — Support within 500.00, Finance without limit — so the use case stays testable
      without a principal. A refused refund changes nothing. A refund the provider refuses leaves
      the tickets invalid and the row `Failed`, which is the finance queue: money is owed, not
      tickets.

- [x] **Voids.** No money moves, deliberately: withdrawing an admission and returning its price
      are different authorisations, and one role doing both by accident is what spec section 11
      separates them to prevent. A void returns the promo-code use; a refund does not
      (maintainer's decision) — a void means the sale never really happened. Units go back while
      the slot is still ahead.

      Two fixes the tests drove out: `[Required]` on the reason DTO gave 400 where the contract
      says 422, and voiding a redeemed ticket reported "not voidable" because the status check ran
      before the redemption check. Redemption is now checked first in all three transitions, so
      the reason a used ticket cannot be withdrawn is the reason reported.

- [x] **Exchanges between slots, including upcharges.** Surrender, re-price, re-issue: the
      surrendered admissions are marked `Exchanged` and new ones issued against the target slot,
      with `ExchangedFromTicketId` keeping the chain. A difference in the buyer's favour is a
      refund; a difference owed is a second payment intent, so `Payment` gained a `PaymentPurpose`
      (`OrderCheckout` or `ExchangeTopUp`) and the webhook takes the top-up branch instead of
      trying to confirm an order that is already confirmed.

      The audit entry on that path exposed the sixth ADR 0007 instance: `IAuditLog.Record` reads
      the organization and actor from ambient context, and the provider webhook is anonymous, so
      the row had neither and the insert threw a 500. `RecordFor` now takes both explicitly and
      attributes the entry to `payment-webhook`.

- [x] **Offline manifest and batch upload (spec section 10).** `GET /slots/{id}/manifest` hands a
      scanner every admission's state plus the organization's public verification keys, so a gate
      with no network can verify signatures from the manifest alone. `?since=` returns only what
      changed, against an `UpdatedAt` watermark the response itself carries.

      `POST /redemptions/batch` applies queued scans **in `ScannedAt` order, not upload order**, so
      spec section 10's "the earliest scan wins and the duplicate is flagged" holds even for a
      device that serialised its queue backwards. Unreadable scans — a device offline for hours
      reads car park passes and supermarket codes — are recorded with their outcome and do not
      fail the batch the real admissions are in.

      Across batches the rule is honoured only as far as it honestly can be, and the limitation is
      recorded rather than hidden: if another device already uploaded an admission for the same
      ticket, this scan is flagged a duplicate even when its own timestamp is earlier.
      Re-attributing an admission would rewrite a gate report somebody may already have read, and
      the clocks those timestamps come from are not synchronised anyway. Both scans appear in the
      report with their own times, so a human can see which gate was first.

      Both endpoints scope to the device's venue from its token. My first version of the test set
      `TenantOverride`, which masked that claim — ADR 0007's own trap, in a test written after the
      ADR. All five tests answered 403 until the override came out, which is the ADR working.

- [x] **Slot cancellation (spec section 11).** `POST /slots/{id}/cancel` answers **202**: the slot
      stops selling and `slot.cancelled` is queued in the same transaction, but voiding every
      ticket and refunding every order runs in the worker, in batches of 100. A sold-out slot
      carries thousands of admissions and as many provider calls; one transaction across all of
      them fails at the first refusal with no record of what already succeeded.

      Progress is a `SlotCancellation` row, readable at `GET /slots/{id}/cancellation` — spec
      section 11 asks for it, and an operator who has just called off a sold-out show will ask how
      far it has got. A count in a log file is not an answer anybody can act on. Cancelling an
      already-cancelled slot returns the existing progress rather than starting a second clean-up,
      because the obvious reaction to a slow request is to send it again.

      Each batch commits the voids, the returned units and the `Pending` refunds together, then
      calls the provider — the same ordering as a single refund, for the same reason. Redeemed
      admissions are **excluded from the batch query** rather than skipped after loading: they
      cannot be voided, so leaving them in would hand every pass the same unvoidable rows, and a
      full batch of them would never finish. Completion is a short batch, so the final pass never
      declares victory on a count it only assumed.

      The clean-up charges no fee — the venue called the event off, so keeping part of the buyer's
      money for the privilege would be indefensible — and skips an order a support agent already
      refunded in full rather than refunding it twice.

#### Fixed 2026-12-22: the promo-code return bound the ambient tenant — ADR 0007, seventh instance

Writing the slot-cancellation job surfaced it. `IPromoCodeStore.ReturnForOrderAsync` bound
`@OrganizationId` from `ITenantContext`, and the job has no tenant, so the statement would have
matched zero rows and returned zero — which is also exactly what "this order used no promo code"
looks like. An undercounted campaign has **no symptom anyone would notice**, unlike the M4 hold
defect that at least threw. The organization is now an explicit parameter on the port, taken from
the ticket or order the caller already loaded, as `ConvertHoldAsync` and `ReleaseHoldAsync` were
fixed in M4.

Found by reading the implementation before calling it rather than by a failing test, which is the
uncomfortable part: nothing in the suite would have caught it.

#### Fixed 2026-12-22: a duplicate webhook delivery answered 500

Found in a real Stripe run, not a test. Two deliveries of one `payment_intent.succeeded` arrived
concurrently; both passed the "is this order already confirmed" check before either committed, so
the loser's `UPDATE` matched no rows and `EfUnitOfWork` translated that into
`StaleResourceException` — a **500**, to a provider that responds by redelivering forever.

The duplicate-key error logged beside it was a red herring: that is the inbox's unique index
rejecting the second copy exactly as invariant 5 intends, logged by EF before the repository
catches it. Diagnosing this cost two wrong theories before reading the stack.

`IUnitOfWork` gained `TrySaveChangesAsync`, which reports a lost concurrency race as `false`
instead of throwing, and the webhook path uses it. Losing that race is not a stale ETag to report
— it means the other delivery applied the same outcome a millisecond earlier, so success is the
honest answer. Kept separate from `SaveChangesAsync` rather than changing its behaviour, because
on an admin edit a lost race genuinely is a `412` the caller must see.

#### Known gap: who may read a ticket's code

`GET /tickets/{id}/barcode` and `GET /orders/{id}/tickets` are `[Authorize]` with no role
requirement, so any authenticated user **in the organization** can fetch any of its admission
codes. For a box-office operator reprinting a ticket that is correct. For a self-service buyer it
is not: nothing today ties an order to the person who placed it, because customer identity does
not exist yet — carts carry an optional `CustomerReference` and nothing more.

Tightening this needs a customer-identity concept rather than another role, so it is deliberately
left open rather than papered over with a role check that would also lock out the box office.
Recorded here because the authorization on these two endpoints is **not** finished, and reading it
as finished would be the mistake.

#### Known gap: a refund left `Pending` by a crash has nothing that retries it

Every refund path — single, exchange, slot cancellation — writes the row, commits, then calls the
provider. That ordering is deliberate and is what makes a crash *recoverable*: the id is the
provider's idempotency key, so the call can safely be made again. But nothing makes it again.
`IRefundRepository.ListFailedAsync` is the finance queue for refunds the provider **refused**; a
refund still `Pending` because the host died between the commit and the call is in no queue at
all, and the order already reads as refunded so no later pass will try.

The fix is a reconciler pass over `Pending` refunds older than a few minutes, which belongs
alongside the other reconcilers in M6 rather than bolted onto M5. Recorded here because the
window is real, small, and silent: the buyer's tickets are void and their money has not moved.

#### Known gap: `MaxRedemptions` is always 1

The aggregate, the guarded `UPDATE` and the manifest all carry `MaxRedemptions` and the
three-entry case is tested directly, but nothing configures it: `TicketType` has no multi-entry
setting, so every issued ticket gets 1. Multi-day and multi-entry passes are a product-catalogue
feature, not a ticket one, and belong with the per-product entry window that is also still
missing.

#### Known gap: no per-product entry window

`ValidFrom`/`ValidTo` come from the slot's own start and end. A venue that admits from an hour
before doors, or a day pass valid until closing, cannot express that yet — the setting would live
on `Product`, and adding it now would change the catalogue schema outside this milestone.

715 tests green (274 unit, 441 integration), `dotnet build -warnaserror` clean,
`dotnet format` clean.

### Fixed 2026-12-21: three defects found by running the Stripe demo by hand

All three were invisible to 574 passing tests for the same reason: **the test harness configured
something the real host configures differently**, so the suite proved a property of a
configuration nobody runs. They were found in the order below, each one uncovered by fixing the
previous, which is itself the lesson — the first fix moved the failure rather than removing it.

1. **Role claims (`fix(api): authorize on Keycloak's roles claim`).** `RoleClaimType` named
   `ClaimTypes.Role`; Keycloak emits `roles`. Every role-protected endpoint answered 403 to a
   valid token. The test factory minted `ClaimTypes.Role` too, and `WhoAmIController` read both
   names and merged them, so the one endpoint checked by hand in M1 looked healthy.

2. **The worker could not run at all.** `src/Ticketing.Worker/appsettings.json` was still the
   project template: no connection strings, and a `UserSecretsId` different from the API's, so
   the Stripe keys set during the demo were invisible to it and `Payments:Provider` fell back to
   `FakePaymentGateway`. Every job failed every pass while the host reported "Application
   started", because the connection string resolves inside each tick rather than at startup.
   Program.cs now refuses to start without it.

3. **The reconciler expired a paid order, and the webhook would have refunded every real
   payment.** Two separate tenant-scoping defects on the paths that have no tenant:
   `GetByOrderAsync` enforced the global query filter, so a payment that existed read as null and
   the reconciler took the "checkout never got an intent" branch; and `ConvertHoldSql` /
   `ReleaseHoldSql` bound `@OrganizationId` from ambient tenant context, which is `Guid.Empty` in
   the worker *and* in the anonymous webhook request, so neither statement matched. The
   organization is now an explicit argument on `ConvertHoldAsync` and `ReleaseHoldAsync`; the SQL
   keeps its guard, so invariant 1 is unchanged.

   The webhook defect was the serious one: `PurchaseFlowTests.PostWebhookAsync` reused the
   caller's authenticated client, so the suite's callbacks carried a bearer token with `org_id`.
   Stripe sends none. In production every successful payment would have failed hold conversion
   and been refunded as `RefundedUnavailable` with the seats sitting there held for that order.
   The helper now builds its own anonymous client.

Regression cover added, each written to fail if the fix is reverted: a `ClaimTypes.Role` token is
refused by a role-protected endpoint; the reconciler is exercised with the tenant cleared to
`Guid.Empty`, as `NoTenantContext` leaves it; and the cross-tenant release test passes a
stranger's organization id directly instead of mutating ambient state.

**This pattern needs a rule, not three fixes.** See the open question below.

### Fixed 2026-12-19: role claims from Keycloak were ignored by every role policy

Found while walking the Stripe demo by hand — the first time a real Keycloak token met a
role-protected endpoint. `ConfigureJwtBearerOptions` set `RoleClaimType = ClaimTypes.Role` with
`MapInboundClaims` off, but Keycloak's realm-roles mapper emits a flat `roles` array. Every policy
looked for a claim no real token carries: `GET /api/v1/whoami` answered 200 with
`"roles":["OrgAdmin"]` while `GET /api/v1/venues` answered 403.

Three things conspired to hide it for four milestones:

1. `TicketingApiFactory.CreateToken` minted `ClaimTypes.Role`, so 340 integration tests agreed
   with the API about a claim name the identity provider never uses. The suite proved
   authorization worked against a token shape no caller presents.
2. `WhoAmIController` read **both** claim names and merged them, so the one endpoint anyone
   checked by hand in M1 reported roles the policies could not see.
3. `/whoami` is the only endpoint without a role policy, so M1's exit criterion could pass
   while every role-gated route was broken.

Fixed by naming the real claim (`RoleClaimType = "roles"`), minting that shape in the test
factory, and dropping the dual read in `WhoAmIController` — the merge was the camouflage, so
keeping it would have left the trap armed. `AuthenticationTests` now pins both directions: a
`roles` token is authorized, and a `ClaimTypes.Role` token gets 403. Without that second case a
revert stays green. Verified against live Keycloak: `/api/v1/venues` now answers 200.

### Settled 2026-12-21: what a test may substitute — ADR 0007

Three critical defects in one session shared a root cause: a test substituted a **host
configuration value** — a claim name, a tenant, an authorization header — and so asserted against
a configuration that no deployment uses. Substituting a *dependency* (`FakeTimeProvider`,
`FakePaymentGateway`, Testcontainers for SQL) has never had this effect, because the substitute
answers the same contract the real one does.

The rule is now
[ADR 0007](design/adr/0007-tests-may-substitute-dependencies-not-host-configuration.md): a test
may replace a dependency behind a port, never a value the host supplies as configuration. The
review question is "if this value were wrong in production, would this test still pass?"
`TenantOverride` survives for tests resolving services outside a request, but any test of a worker
or webhook entry point must leave it empty. Mechanical enforcement was considered and deferred,
with reasons, in the ADR.

### Settled 2026-12-21: enums travel as names — ADR 0006

Responses now carry `"status": "Confirmed"` rather than `"status": 2`, via a single
`JsonStringEnumConverter` registered in `TicketingJson` and shared by the API and the test suite.
Input accepts names **and** numbers, so the numeric form in the demo document still works.

[ADR 0006](design/adr/0006-enums-on-the-wire-as-names.md) records why this breaking response
change was made inside v1 rather than deferred to v2: no partner has integrated, the only
consumers are this repository and the demo, and the window closes the moment a partner token is
issued. The deciding argument was not readability but renumbering — inserting an enum member
silently changes the meaning of every number already published.

Two things fell out of it worth knowing:

- `ProductKind` as the string `"Event"` used to be a 400, which is what the demo document sent.
  Anyone reading the OpenAPI document and writing the obvious client hit that too.
- Switching the wire shape broke 16 tests, because 21 reads used `client.GetFromJsonAsync` rather
  than `content.ReadFromJsonAsync` and so still deserialised with framework defaults. They now go
  through the shared options. Loud failure was the right outcome: per-call options would have let
  the test client keep its own view of the contract silently.

### M4 Done

- [x] **Idempotency store, filter and purge.** `Idempotency-Key` enforced on carts, cart items and
      checkout. The race between two concurrent retries is resolved by the unique index rejecting
      the second insert, not a read-then-write. Only 2xx outcomes are stored for replay: replaying
      a stale 409 would be worse than letting the client try again. In-progress records are purged
      after 15 minutes so a dead request cannot lock a client out of retrying for a day.

- [x] **Carts.** Each line owns the hold protecting it, and the cart lives as long as its holds.
      The channel is bound from the token at creation and never changes, so a cart cannot be
      priced at a partner's net rate and checked out as a direct sale.

- [x] **Orders with the spec section 9 state machine**, and prices frozen onto each line as the
      JSON the engine produced (invariant 4). Refunds read those figures back rather than
      recomputing them.

- [x] **The checkout saga.** Holds verified and extended, basket re-priced, order and cart
      committed together, then the payment intent. Each ordering choice is about which failure is
      survivable; the reasoning is on `CheckoutService`.

- [x] **Payment gateway port, in-memory fake and Stripe adapter.** No card data crosses the
      boundary (invariant 6). The fake enforces provider-like idempotency and refuses to
      over-refund, because those are the behaviours the saga depends on.

- [x] **Outbox and inbox.** Events are staged by the same `SaveChanges` as the change they
      describe (invariant 5) and published by the worker; webhook deliveries are deduplicated by
      the provider's event id through a unique index.

- [x] **Webhooks.** Signature-verified and anonymous, because a provider has no token. The status
      code is the retry instruction: 200 handled or already seen, 500 transient, 400 bad signature
      and never worth retrying.

- [x] **Reconciler.** Answers "the webhook never arrived" and "the instance crashed mid-step". The
      only component that treats the provider rather than this database as the source of truth
      about money. When the provider is unreachable it changes nothing, because guessing either
      way is worse than another pass.

- [x] **Promo-code use limits.** Closes the gap M3 recorded. Conditional increment in the order's
      transaction; 200 concurrent orders against a 100-use code grant exactly 100. A void returns
      the use, a refund does not.

### M3 Done

**M3 Inventory and pricing** — complete 2026-12-19. Exit criterion met.

*Exit criterion:* the 1,000-parallel-holds test passes.

### M3 Done

- [x] **Inventory pools and atomic hold placement.** Invariant 1's enforcement point: one
      conditional `UPDATE ... OUTPUT` that checks and writes in a single statement, with the hold
      row inserted in the same server-side transaction so the pool lock never spans a network hop.
      `InventoryPool` exposes no instance methods at all, asserted by a reflection test, and the
      mapping sets the counters to `PropertySaveBehavior.Ignore` so EF cannot write them on
      update. `CK_Inventory_Bounds` is proven by attempting an oversell through raw SQL.
      Commit `f4ea5a5`.

- [x] **Hold lifecycle.** Release, convert and extend, each guarded by `WHERE Status = 'Active'`.
      The hold row is the lock, not the pool: every transition moves the hold out of Active first
      and adjusts counters only from that update's `OUTPUT`, so of two concurrent callers exactly
      one reaches the counters. Conversion re-tests expiry in SQL, and extension is capped at once
      by `ExtendedAt IS NULL`. Hold duration is per product, with a 60-minute ceiling.
      Commit `09a355e`.

- [x] **Expiry sweep.** Worker job, 15 seconds, batches of 500, served by the
      `(Status, ExpiresAt)` index. A tick drains up to 20 batches so a post-outage backlog clears
      in minutes rather than hours. The worker declares `NoTenantContext`, so every EF query filter
      fails closed and the one deliberately cross-tenant statement says so in its own SQL.
      Commit `14f39d1`.

- [x] **Capacity rules and the availability cache.** Lowering capacity is refused rather than
      partially applied, and reports how many units are committed. The audit row is written inside
      the capacity statement's own transaction (invariant 9). Sales windows and per-order quantity
      limits are checked before the hold statement. Availability is cached in Redis for 2 seconds
      and evicted on every inventory change, degrading to a database read when Redis is
      unreachable. Commit `944ca17`.

- [x] **Channel allotments.** Dedicated pools per channel, drawn before the shared pool and
      falling back to it only when permitted. Allotted units are carved out of shared rather than
      added alongside it, so no sequence of allotment edits changes a slot's total capacity.
      Unsold units return at a configured release time. Commit `2671de7`.

- [x] **Pricing engine, price rules and quotes.** A pure function in the domain: stages in fixed
      order, priority within a stage, non-stackable stopping only its own stage, rounding to the
      minor unit at every step. Tax runs outside the engine because ADR 0005 made stage 7 a
      possible network call. Rules are configuration interpreted at quote time, so a price change
      needs no deployment. `POST /quotes` holds no inventory. Commit `3779302`.

### M2 Done

**M2 Catalog and admin** — complete 2026-12-19. Exit criterion met.

*Exit criterion:* a product created, configured and published via the API.

### Done

- [x] **Organization provisioning.** [ADR 0002](design/adr/0002-organization-provisioning.md)
      accepted and implemented, unblocking every tenant-scoped use case in the milestone.
      `Organization.Provision` takes the identity rather than generating one, `DbSeeder` writes
      the organization and its audit row in one transaction, and `--seed` provisions then exits
      without binding a port. `PlatformTenantContext` narrows the query filter to the
      organization being seeded rather than bypassing it, so `IPlatformScope` was not needed
      and is deferred to M4, where the outbox dispatcher gives it a real cross-tenant caller to
      be designed against. Commit `f47fc87`.

- [x] **Venues.** Full CRUD with the plumbing the rest of M2 reuses: `ICurrentActor`,
      `IUnitOfWork`, `IAuditLog`, cursor pagination and ETag/`If-Match`. Another tenant's venue
      is 404 rather than 403; a missing `If-Match` is 428 and a stale one 412. Commit `4cd47b5`.

- [x] **Products.** Draft/Published/Archived, with the spec §12.6 publish gate decided in the
      domain rather than the service, so no code path can publish an unsellable product.
      Publish and archive are idempotent, and re-publishing deliberately does not re-run the
      gate. Commit `f8c7bd6`.

- [x] **Ticket types.** Per-product admission categories: a stable code unique within the
      product, a display name, an optional base price and per-order quantity limits, with
      activate/deactivate instead of deletion. Introduces `MoneyDto`, the project-wide wire
      shape for money. Commit `900497b`.

- [x] **Slots, with DST-correct bulk generation.** A recurrence rule expands into occurrences
      per local date rather than by adding 24 hours, so a run crossing a daylight saving
      boundary keeps its local start time. A local time the clocks skipped is omitted; one that
      happens twice resolves to the first instant. Verified against `America/New_York` for both
      the March and November 2027 transitions. Bulk create is all or nothing and refuses a
      range that already has slots. Commit `c762bd6`.

- [x] **Audit trail read endpoint.** `GET /audit`, newest first, filterable by entity type, one
      row's id and a timestamp range. OrgAdmin only: the trail names who performed each action,
      which is more sensitive than the records it describes. Commit `6773119`.

- [x] **Users and roles.** `AppUser` is the organization's record of a provisioned person;
      identity and role grants stay in the OIDC provider. The organization's last active OrgAdmin
      can neither lose the role nor be disabled. Role changes replace the whole set rather than
      applying a delta. The canonical role list moved to the domain, with a test that fails the
      build if it and the API's policy constants drift in either direction.
      [ADR 0004](design/adr/0004-user-records-and-identity-provider-boundary.md).
      Commit `d9ba338`.

- [x] **Disabling a user is enforced.** `UserStatusMiddleware` checks the caller's recorded
      status immediately after authentication, so a withdrawn user is refused on their very next
      request with a 403 carrying `APP_USER_DISABLED`, rather than when their token happens to
      expire. Amends ADR 0004, which had deferred this to M4 on the mistaken premise that it
      needed Redis: the check is one seek on an index this milestone already created, and reading
      SQL per request is stricter than the spec's 60-second window, not weaker. Machine tokens
      and anonymous endpoints are exempt, and withdrawal is scoped per organization. Also
      corrects ADR 0004's decision 1, which was headed "the API owns authorization" — the
      provider asserts roles, and the record is a deny list, not an allow list.

### M1 Done

- [x] Repo scaffolding: `.gitignore`, `.editorconfig`, `.gitattributes`, `global.json`
      (SDK 10.0.404), `Directory.Build.props`, `Directory.Packages.props`, and a local tool
      manifest at `.config/dotnet-tools.json` with `dotnet-ef` 10.0.16.
- [x] `docs/progress.md` created (was an empty, misnamed `progress.md.md`).
- [x] Verified with a throwaway project that the props are evaluated (`net10.0`, nullable,
      warnings-as-errors, central package management) and that the `.editorconfig` rules
      actually fail a build on violation rather than sitting inert.

- [x] **Step 1 — solution skeleton.** `Ticketing.slnx` with 5 src + 2 test projects,
      project references enforcing the inward dependency rule, template cruft removed,
      xUnit v3 on Microsoft.Testing.Platform. Build clean with `-warnaserror`, 3 tests green.

- [x] **Step 2 — docker compose.** SQL Server 2022, Redis 7.4, RabbitMQ 4 and Keycloak 26.4,
      all with working healthchecks. Keycloak imports `docker/keycloak/ticketing-realm.json`
      on start. Verified by a cold `docker compose down -v && docker compose up -d --wait`:
      all four healthy in ~27s, and both the staff password grant and the partner
      client-credentials grant return tokens carrying `aud=ticketing-api`, `org_id`,
      `roles` and `channel_id`. See `docker/README.md`.

- [x] **Step 3 — domain primitives and base entities.** `Entity`/`AggregateRoot`, `Result`,
      `Result<T>`, `Error`, `Currency`, `Money`, and the five M1 entities (Organization,
      Venue, AuditEntry, OutboxMessage, IdempotencyRecord). 84 unit tests green.

- [x] **Step 4 — persistence and first migration.** `TicketingDbContext`, entity
      configurations for the two table shapes from ADR 0001, `OrganizationId` global query
      filters that fail closed, and the `InitialCreate` migration. Verified against a real
      SQL Server: the migration applies to an empty database, the PKs and clustered indexes
      have the intended physical shape, the query filter scopes rows and can be bypassed for
      cross-tenant jobs, `rowversion` produces `DbUpdateConcurrencyException` on a stale
      write, and the idempotency unique index rejects a duplicate. 94 tests green.

- [x] **Step 5 — request pipeline and problem details.** Middleware in the spec section 2
      order, correlation id on every response and log line, Serilog request logging, the
      `GlobalExceptionHandler` and `ProblemDetailsBuilder`, and the central `ErrorCatalog`
      mapping domain error codes to HTTP statuses. 120 tests green across three consecutive
      runs.

- [x] **Step 8 — CI.** `.github/workflows/ci.yml` on `ubuntu-latest`: restore with a NuGet
      cache, `dotnet format --verify-no-changes`, `build -warnaserror`, unit tests,
      integration tests on Testcontainers, OpenAPI export, and TRX plus OpenAPI artifacts.
      The export step was rehearsed locally against a Release build.

- [x] **Steps 6 and 7 — versioning, OpenAPI, Scalar, health checks and JWT auth.** URL-segment
      versioning with `api-supported-versions`, one OpenAPI document per version at
      `/openapi/v1.json`, Scalar at `/docs`, `/health/live` and `/health/ready`, JWT bearer
      against Keycloak, and the authenticated `GET /api/v1/whoami` probe. Verified by hand
      against the live stack with real Keycloak tokens for both a staff user and a partner
      service account, and by 23 new automated tests. 135 tests green.

- [x] **Tooling and docs correctness pass (2026-12-18).** Three defects found while rehearsing
      the M1 live demo, all fixed on `feat/m1-foundation`:
      `Microsoft.EntityFrameworkCore.Design` was unreachable from the startup project and
      `TicketingDbContextFactory` was shadowing application configuration, so neither
      documented `dotnet ef` command worked ([ADR 0003](design/adr/0003-ef-design-time-context-resolution.md));
      CLAUDE.md's fast-loop `dotnet test --filter Category=Unit` exits 8 because
      `Ticketing.IntegrationTests` matches zero tests; and CLAUDE.md advertised the API on
      `https://localhost:5001` when `launchSettings.json` binds 5070/7276.

### Exit criteria

**M4.** An end-to-end purchase in Stripe test mode, and every failure case in spec section 9 with
a passing test.

- [x] Every spec section 9 failure row has a test: card declined (order stays `PendingPayment`
      with holds intact), buyer abandons (reconciler expires it and releases the units), payment
      succeeds after the holds went (refunded automatically, `RefundedUnavailable`, never
      oversold), webhook never arrives (reconciler applies the real status), client times out on
      checkout (same key replays the same order; a *different* key still returns the same order,
      because the cart's own guard is what stops one cart becoming two), and instance crashes
      mid-step (every step is a committed transaction, and the reconciler finishes it).
- [x] **End-to-end purchase in Stripe test mode — done 2026-12-21.** Run against live Stripe test
      mode with the API, the worker and `stripe listen` all up: cart → hold → checkout → intent
      confirmed with `pm_card_visa` → `payment_intent.succeeded` forwarded → order `Confirmed`,
      payment `Succeeded`, `held` 0 and `sold` 2 on a 100-unit slot. Resending the event left
      `sold` at 2 with one `InboxMessages` row, proving the inbox deduplicates on Stripe's event
      id, and a forged `Stripe-Signature` was refused with `400
      PAYMENT_WEBHOOK_SIGNATURE_INVALID`, confirming nothing.

      **The first attempt failed, and that is the point of having run it.** It exposed three
      defects the suite could not see (above), including a webhook path that would have refunded
      every successful payment. The earlier claim that this criterion was merely "unverified
      paperwork" over a proven saga was wrong: the saga was proven only in a configuration that
      does not exist in production.

      The automated pipeline is still covered by `PurchaseFlowTests` against the in-memory
      adapter, which CLAUDE.md
      requires for automated tests, so what the manual run adds is confidence in the adapter and
      in Stripe's real signature verification — not in the saga.

      Two defects in that demo document were found and fixed on 2026-12-19 when the maintainer
      started the run: it named a Keycloak client (`ticketing-admin`) and user
      (`admin@example.test`) that do not exist in the realm import, and it sent `ProductKind` as
      the string `"Event"`, which the API rejects. The token request and the product payload are
      now verified against the live stack. Steps 1–5 are confirmed as far as authorization and
      request binding; steps 6–8 remain shape-checked against the DTOs but unexercised, because
      running them writes to the dev database and needs the Stripe keys anyway.

**M3.** The 1,000-parallel-holds test passes.

- [x] `PlaceHold_With1000ParallelBuyersOn100Units_Grants100AndCountersReconcile` starts all 1,000
      attempts before awaiting any, against real SQL Server. Exactly 100 succeed, `Held` lands on
      100, and the 100 granted hold ids match the 100 live rows exactly. A multi-unit variant
      covers the awkward case: 3-unit baskets against 100 units means 33 succeed and one unit is
      left permanently unsellable, which is where an off-by-one in the `>=` would surface.
- [x] Every other inventory race has its own test: concurrent release (exactly one wins),
      convert-versus-release (exactly one applies), concurrent sweepers (each hold expired once),
      capacity lowering against live buyers, and concurrent allotment resizing (total capacity
      conserved).

**M2.** A product created, configured and published via the API.

- [x] `ProductLifecycle_CreateConfigureThenPublish_Succeeds` drives venue → product → ticket
      type → slots → publish through the HTTP API against a real SQL Server, and asserts the
      product ends `Published`. It also asserts that publishing is refused while the product is
      unconfigured, so the test proves the gate rather than merely reaching the end state.
- [x] Each publish rule has a test naming the refusal it causes: no ticket types, a ticket type
      without a price, only deactivated ticket types, and no future slots.

**M1.** An authenticated endpoint works from `/docs`, and CI is green.

- [x] An authenticated endpoint works: `GET /api/v1/whoami`, verified against the live stack
      with real Keycloak tokens and by 8 automated tests.
- [x] CI is green: run 49664107999 passed in 1m31s, uploading the TRX results and the
      OpenAPI document as artifacts.

Known cosmetic issue: the runners annotate every run because `actions/upload-artifact@v5`
still targets Node.js 20. There is no newer version; it clears when upstream ships one.

### Carried into M5

Deferred deliberately, each with the milestone that picks it up:

- **Ticket issuance** hangs off the `order.confirmed` outbox event (spec section 10). The
  confirmation path queues the event inside its transaction; nothing consumes it yet.
- **Refunds, voids and exchanges** (`AfterSaleController`). `Order.Refund` and the promo-code
  return path exist and are tested, but no endpoint calls them.
- **Returning a promo-code use on void** is implemented and tested in the store; wiring it to the
  void endpoint is M5, since that endpoint does not exist yet.
- **`RequiresTaxReview` has no report yet.** The flag is set and indexed; the reconciliation report
  that selects on it is M6 (ADR 0005).

### Was carried into M4

- **Pricing rule caching.** Spec section 7 caches a product's rules in memory and Redis, keyed by
  product and rule-set version. Today a quote reads them once from an indexed query. Added when
  quote volume justifies it; the port is already narrow enough to decorate.
- **Promo-code use limits.** Spec section 7 wants total-use and per-customer caps incremented with
  the same atomic conditional update as inventory. The rule's promo code gates whether it applies,
  but nothing counts uses yet, so a 100-use code is currently unlimited. **This is a known gap, not
  a nicety.** It needs the order pipeline in M4 to have something to count against.

  Design settled, to be built with the checkout saga:

  - `PriceRule` gains `TotalUseLimit`, `PerCustomerLimit` and a `TotalUses` counter; a
    `PromoCodeRedemption` row per use carries the per-customer count and the audit trail, with
    `UNIQUE (PriceRuleId, OrderId)` making a retried checkout idempotent.
  - The counter is consumed by a conditional `UPDATE ... WHERE TotalUses < TotalUseLimit`, the same
    shape as the hold statement. A read-then-write fails under exactly the traffic a promo code
    attracts.
  - Consumed **at checkout, in the order's transaction** — not at quote time, where a browsing
    buyer would burn the code, nor at hold time, where abandoned carts would. That is also the
    moment prices freeze onto `OrderLine` (invariant 4).
  - A code exhausted between quote and checkout needs no new error: re-pricing without it moves the
    total, which is what `409 PRICE_CHANGED` already exists to report. At quote time the count is
    read as advisory and an exhausted rule is skipped, so the buyer is not shown a discount they
    cannot have — the same advisory/authoritative split as availability versus the hold statement.
  - **Void returns the use; refund does not** (maintainer's decision, 2026-12-19). A void means the
    sale never really happened; a refund means the code was used and the buyer changed their mind.
    Neither columns nor limits are added before the enforcement: a `TotalUseLimit` an operator can
    set but nothing honours is worse than its absence, because they would believe they had capped
    the campaign.
- **Per-customer hold limits.** Checked before the hold statement per spec section 6, but they need
  a customer identity, which arrives with carts in M4.
- **`POST /carts/{id}/items`**, which is where hold placement becomes a public endpoint. M3 keeps
  it behind the application service rather than publishing surface M4 supersedes.
- **Bulk slot generation as a worker job** (spec §12.4). Synchronous and capped at 2,000 slots
  per request. The worker now exists, so this is a straightforward M4 move.
- **Keycloak admin integration** for inviting users and revoking sessions — M4
  ([ADR 0004](design/adr/0004-user-records-and-identity-provider-boundary.md)). Reading `AppUser`
  status during authorization was on this list and has been pulled forward into M2; the
  60-second status cache stays deferred, now as a performance measure rather than a correctness
  one.
- **Role assignments can drift from the provider** (ADR 0004, limitation 7). Policies read the
  token's role claims, so `PUT /users/{id}/roles` records what was approved but does not change
  what the person can do until Keycloak's roles change too. No test can detect this — the
  authoritative set lives in another system. The fix is write-through plus a reconciler in M4,
  when the admin adapter exists. **This is a known gap, not a tidy-up:** an operator can change
  roles today and see no effect.
- **Venue assignments on `AppUser`**, which gate staff scanning scope, land with redemption
  enforcement in M5.
- **`slot.changed` notifications** when a sold slot moves: needs the outbox, so M4.

## Milestones

| Milestone | Status |
| --- | --- |
| M1 Foundation | Complete, merged |
| M2 Catalog and admin | Complete 2026-12-19. Exit criterion met. |
| M3 Inventory and pricing | Complete 2026-12-19. Exit criterion met. |
| M4 Orders and payments | Complete 2026-12-21. Both exit criteria met; Stripe test-mode purchase verified live. |
| M5 Tickets and after-sale | All 8 slices implemented 2026-12-22. Exit criterion tested end to end; three known gaps recorded above. |
| M6 Channels and readiness | Not started |

## Decisions made

Recorded here when small; as an ADR in `docs/design/adr/` when they shape the architecture.

| Date | Decision | Rationale |
| --- | --- | --- |
| 2026-12-21 | Barcodes signed with per-organization ECDSA P-256 keys, private halves wrapped under a configured master key | Maintainer's choice over one service-level key. A single key makes every tenant's admissions forgeable from one secret, which matters more than usual here because an offline gate trusts the signature and its manifest and nothing else. Wrapping shifts the problem to one master key rather than removing it; a KMS is the destination and `ITicketSigner` is the seam. See [ADR 0008](design/adr/0008-barcode-signing-keys.md). |
| 2026-12-21 | Tickets are issued inside the transaction that confirms the order | Spec §9 step 6, against an M4 note that said issuance would hang off the `order.confirmed` event. Event-driven issuance leaves a window where a buyer holds a confirmed order with nothing to scan, and nothing to reconcile if the consumer never runs. All three confirming paths issue: webhook, zero-total checkout, reconciler. |
| 2026-12-22 | Gate tokens carry `venue_id`, and the redemption statement binds the venue from the claim | Maintainer's choice over modelling a device registry now or shipping without the guard. Spec §10 assumes a device-to-venue mapping that did not exist. Binding from the request body would let a scanner admit any venue's tickets by asking, which is the whole thing the guard prevents. A device registry is the better long-term answer and is deferred to M6, where partner onboarding needs one anyway. |
| 2026-12-22 | Slot cancellation answers 202 and the clean-up is a worker job with a readable progress row | Spec §11 specifies batches of 100 and progress readable through the admin API, which only works if the request and the work are separate records. A synchronous cancel would hold one transaction across thousands of provider calls and leave nothing behind when the first refused. The cancellation row is also what makes a retry safe: progress is the tickets' own status, so a pass that dies mid-batch resumes exactly where it stopped. |
| 2026-12-22 | A cancelled slot's clean-up charges no refund fee and ignores the per-product cutoff | The product's `RefundFee` and `RefundCutoffHours` exist to price a buyer changing their mind. Applying them when the venue calls the event off would charge people for the venue's own decision, and a cutoff would refuse refunds outright on exactly the slots that most need them. |
| 2026-12-15 | SQL Server 2022, not PostgreSQL | Pinned in CLAUDE.md. Closes spec §14 open question. `rowversion` and the §6 `UPDATE ... OUTPUT` hold statement are T-SQL. |
| 2026-12-15 | Keycloak (self-hosted) for OIDC | Pinned in CLAUDE.md compose stack. Closes spec §14 open question. |
| 2026-12-15 | Microsoft.* packages held on the 10.x line | The 11.x line targets `net11.0` and will not restore against this repo's `net10.0`. |
| 2026-12-15 | Local tool manifest, not a global `dotnet-ef` | CI and every machine resolve the same EF tool version. |
| 2026-12-15 | LF line endings repo-wide, via `.gitattributes` | CI runs on `ubuntu-latest`; a CRLF checkout would fail `dotnet format --verify-no-changes` on every run. |
| 2026-12-15 | M1 base entities = Organization, Venue, AuditEntry, OutboxMessage, IdempotencyRecord | Minimum that proves the schema conventions (money, UTC, `rowversion`, org query filter). Later milestones bring their own entities, so no rework. |
| 2026-12-15 | No architecture-test package (NetArchTest / ArchUnitNET) | Project references plus `Ticketing.Domain` holding zero `PackageReference` entries already make a layering violation a compile error. A reflection test in `SolutionSkeletonTests` asserts it too. Revisit if module-to-module rules need asserting from M3. |
| 2026-12-15 | `.slnx` solution format | The .NET 10 SDK's default. `dotnet build`, `test` and `format` all accept it. |
| 2026-12-15 | xUnit v3 on Microsoft.Testing.Platform; no `Microsoft.NET.Test.Sdk`, no `xunit.runner.visualstudio` | The .NET 10 SDK dropped VSTest. Either package reintroduces the VSTest target and makes `dotnet test` fail outright. The runner is selected by the `test.runner` key in `global.json` (not `dotnet.config`, which the SDK ignores for this). |
| 2026-12-15 | Pinned `Microsoft.Bcl.Cryptography` 10.0.16 transitively | `Microsoft.Data.SqlClient` 8.0.0 resolves 10.0.15, which has a high-severity advisory (GHSA-jhxf-6qff-p2jg). Caught by `TreatWarningsAsErrors` at restore. Remove when SqlClient resolves a patched version itself. |
| 2026-12-15 | `Program` is public, not internal | `WebApplicationFactory<Program>` is a parameter on public xUnit test classes, so an internal `Program` fails with CS0051. |
| 2026-12-15 | Keycloak on host port 8180 | 8080 and 8088 are both taken by another local stack on this machine. Override with `KEYCLOAK_PORT`. |
| 2026-12-15 | Realm JSON declares no custom `clientScopes` array | Declaring one replaces Keycloak's built-in set, so `basic`, `profile` and `email` vanish and tokens arrive with no `sub` and an empty `scope`. Clients list the built-ins in `defaultClientScopes` instead. |
| 2026-12-15 | Added `Asp.Versioning.OpenApi` 10.2.3 | Approved by the maintainer. Provides the `AddOpenApi()`/`WithDocumentPerVersion()` wiring the Asp.Versioning analyzers require, so a future v2 gets a document with no hand-written registration. Versions independently of `Asp.Versioning.Mvc`, which is still 10.2.1. |
| 2026-12-15 | `AssumeDefaultVersionWhenUnspecified` left off | Analyzer AV0016: it exists for retrofitting unversioned APIs. Consequence: a controller with no `[ApiVersion]` is unroutable unless marked `[ApiVersionNeutral]`. |
| 2026-12-15 | JWT and health-check config resolved from DI, not at registration | `WebApplicationFactory` adds configuration sources during `Build()`, after `builder.Configuration` has been read, so registration-time reads silently ignore test overrides. |
| 2026-12-15 | Keycloak realm JSON carries no `_comment` keys | Keycloak's importer rejects unknown fields outright and the container exits. Explanation lives in `docker/README.md` instead. |
| 2026-12-18 | No `IDesignTimeDbContextFactory`; `dotnet ef` resolves through the API host | EF prefers a design-time factory over the application host, so the factory's hardcoded placeholder silently shadowed `appsettings.json`. See [ADR 0003](design/adr/0003-ef-design-time-context-resolution.md). |
| 2026-12-18 | `HostAbortedException` is caught and rethrown without logging | `dotnet ef` builds the host then aborts it before `RunAsync`. The catch-all logged that as a fatal startup failure on every migration command. |
| 2026-12-18 | Fast loop is `dotnet test tests/Ticketing.UnitTests`, not `--filter Category=Unit` | The filter runs against every test project; `Ticketing.IntegrationTests` matches nothing and exits 8 ("zero tests ran"), failing the run with 0 failed tests. Project-scoping keeps MTP's no-tests-ran guard intact. |
| 2026-12-19 | Integration tests were writing to the developer's database | `AddInfrastructure` read the connection string at registration time, so `WebApplicationFactory`'s override was ignored and 14 venues plus 17 audit rows leaked into the dev database. Same root cause already recorded above for JWT and health-check options. Fixed by resolving it from DI; every suite run since leaves the dev tables at zero. |
| 2026-12-19 | Ticket type base price is nullable | Spec §12.6 refuses to publish a product with an unpriced ticket type, which only means something if an unpriced one is representable. Storing zero for "not priced yet" would make free admission and unfinished configuration indistinguishable. |
| 2026-12-19 | A tax-service outage falls back to configured rates and flags the order for review | Maintainer's decision. Refusing the sale turns a vendor outage into lost revenue; falling back silently charges a possibly wrong amount with nothing recording it. The order is parked for review, not its inventory: a hold is a ten-minute device with a sweep behind it, so leaving units held would have the sweep reclaim them under a paid order. The hold converts, and the correction is a later adjustment rather than an edit to the frozen breakdown. See [ADR 0005](design/adr/0005-tax-calculation-behind-a-port.md). |
| 2026-12-19 | A tax-flagged order still issues its tickets | Maintainer's decision. The review is a finance review, not a fulfilment hold: withholding tickets would park every order during an outage and turn a vendor's bad day into a customer-facing one. A tax discrepancy is a compliance matter; the buyer has paid. The flag is something a reconciliation report selects on, nothing more. |
| 2026-12-19 | A void returns a promo-code use; a refund does not | Maintainer's decision. A void means the sale never really happened, so the campaign should not be charged for it; a refund means the code was used and the buyer changed their mind. Built with the checkout and after-sale paths in M4. |
| 2026-12-19 | Inventory counters are unreachable from C# | `InventoryPool` has no instance methods and its counters are mapped `PropertySaveBehavior.Ignore`, so EF writes them on insert and never on update. Invariant 1 enforced structurally: a convenience `pool.Hold(2)` would read fine to a reviewer and oversell under contention. |
| 2026-12-19 | Hold transitions move the hold row first, then the counters | Spec §6's ordering. The hold row is the lock: two concurrent releases both try to leave Active, one loses, and only the winner's `OUTPUT` reaches the pool. Adjusting the pool first would let both decrement and strand units. |
| 2026-12-19 | Allotments carve units out of the shared pool | Treating an allotment as extra capacity would let every partner block quietly raise a building's occupancy. A conservation test asserts a slot's total across concurrent resizing. |
| 2026-12-19 | Allotment deltas are computed server-side under `UPDLOCK, HOLDLOCK` | A client-computed delta let two concurrent resizes of one allotment both debit the shared pool, losing units from the total. Found by the conservation test; the original code comment claimed the opposite. |
| 2026-12-19 | Tax runs outside the pricing engine | ADR 0005 makes stage 7 a possible network call. Putting it inside would make the engine async or place I/O in something that has to stay deterministic for checkout re-pricing and refunds. |
| 2026-12-19 | Integration tests run against a named database, not `master` | Production never runs on `master`, and `ALTER DATABASE ... SET READ_COMMITTED_SNAPSHOT` is illegal there, so spec §6's required setting was being skipped with no error. The fixture now creates and migrates `TicketingTests`. |
| 2026-12-19 | Validation attributes go on record parameters, not `[property:]` | .NET 10 validation throws `InvalidOperationException` at request time for a record whose metadata targets the generated property. `SetCapacityRequest` and `SetAllotmentRequest` shipped with this and would have returned 500 on first HTTP use; the slices' tests drove the service, not the endpoint. |
| 2026-12-19 | Tax is a tax-service integration, behind `ITaxCalculator` | Maintainer's answer to the spec §14 open question. Contradicts spec §7 ("Phase 1 uses configured rates"), which should be amended. The port boundary is what §7 itself identifies as stable, so the configured-rate adapter stays as fallback and test implementation rather than being discarded. See [ADR 0005](design/adr/0005-tax-calculation-behind-a-port.md). |
| 2026-12-19 | Disabled-user enforcement pulled forward from M4 into M2 | ADR 0004 deferred it on the premise that it needed the 60-second cache and therefore Redis. Wrong premise: it is one seek on the unique `(OrganizationId, Subject)` index M2 already created, and per-request SQL is stricter than a 60-second window. Leaving it would have shipped a `disable` endpoint that answers 200 while changing nothing — the same defect the ADR refused for invites. |
| 2026-12-19 | Recorded user status is a deny list, not an allow list | Keycloak asserts roles, so a token whose subject has no local record still authorizes on its claims. The alternative — no record means no access — would lock out every machine token and every person provisioned in the provider but not yet here. `UserAccessStatus` has three states so `NoRecord` can never collapse into `Active`. |
| 2026-12-19 | Authenticated requests now touch SQL on every endpoint | A consequence of the status check, accepted deliberately. `AuthenticationTests` needed a database as a result. Better paid now than retrofitted into M3's tuned hot paths. |
| 2026-12-19 | Money on the wire is a string amount, never a JSON number | JSON numbers are IEEE 754 doubles in most clients, and 25.10 does not survive that round trip exactly. `MoneyDto` parses invariant-culture only, so `1,50` is refused rather than read as 150. |
| 2026-12-19 | Recurrence expands per local date, not by adding 24 hours | A run crossing a DST boundary must keep its local start time. Adding fixed 24-hour steps shifts a 09:00 opening to 08:00 or 10:00 for half the year. |
| 2026-12-19 | Bulk slot create is all or nothing, with a unique index on (Org, Product, StartsAt) | Re-running a rule would otherwise double every slot in the range. An operator resubmitting gets a 409 rather than a silently duplicated run. |
| 2026-12-19 | Only one index on `Slots(OrganizationId, ProductId, StartsAt)` | It serves both the §13 hot-path range read and the uniqueness constraint. A second non-unique index on identical columns would be dead weight on an insert-heavy table. |
| 2026-12-19 | Readiness counts only *active* ticket types and *future scheduled* slots | A product whose categories are all withdrawn, or whose occurrences have all happened or been cancelled, has nothing a buyer could choose, however complete the rest looks. |
| 2026-12-19 | `GET /audit` is OrgAdmin only | The trail names who performed each action, which is more sensitive than the records it describes. A ProductManager may change a product but not read who else changed what. |
| 2026-12-19 | `POST /users` links an existing provider subject rather than inviting by email | Keeping the invite shape behind a no-op adapter would answer 201 to an invitation nobody received. An endpoint that does less and says so beats a stub that silently succeeds on an outward-facing action. See [ADR 0004](design/adr/0004-user-records-and-identity-provider-boundary.md). |
| 2026-12-19 | Canonical role names live in the domain, not the API | The "last administrator" rule is a domain rule and has to know which name means administrator. `RoleNameConsistencyTests` fails the build if the domain list and the API's policy constants drift in either direction. |
| 2026-12-19 | `AppUserRole` is a record class, not a record struct | EF Core requires an owned collection's element to be a reference type. Equality stays structural, which the role set comparisons rely on. |
| 2026-12-19 | Roles are a child table, not a delimited column | The last-administrator rule needs a reliable count of administrators; a `LIKE` over a delimited string breaks the first time one role name is a substring of another. |
| 2026-12-18 | All CLI commands, docs and demos are PowerShell | Maintainer's standing instruction: this is a Microsoft stack developed in the Microsoft terminal. Recorded as a CLAUDE.md rule in `92a7010`, with the Windows PowerShell 5.1 traps that break naive translation from bash. |
| 2026-12-15 | Logging goes through `[LoggerMessage]` source generators | CA1848 is left enabled rather than suppressed; the spec's p95 latency targets make the allocation and eager formatting of the `ILogger` extension methods worth avoiding. Disabled in tests only. |

## Resolved: GUIDv7 does not cluster sequentially on SQL Server

**Status: resolved 2026-12-15. See [ADR 0001](design/adr/0001-guid-v7-keys-and-clustering-on-sql-server.md).**

Decision: keep GUIDv7 as the identity and primary key everywhere, but on high-volume tables
declare the PK `NONCLUSTERED` and cluster on a `BIGINT IDENTITY` shadow column named
`Sequence`. Low-volume configuration tables keep a clustered GUID PK. `Sequence` is a storage
detail: it is a shadow property, so it never reaches the domain, a DTO or the API.

**Still outstanding:** the clustering rationale in CLAUDE.md ("they are time-ordered, so
inserts don't fragment the clustered index") and the identical sentence in spec §3 are
misleading for SQL Server and should be reworded. Flagged to the maintainer; not changed
unilaterally because CLAUDE.md is the maintainer's document.

The original finding, for the record:

CLAUDE.md and spec §3 both justify `Guid.CreateVersion7()` with "they are time-ordered, so
inserts don't fragment the clustered index". That rationale does not hold on SQL Server.

GUIDv7 puts its 48-bit timestamp in the **first** six bytes. SQL Server's `uniqueidentifier`
comparison sorts by the **last** six bytes first. Verified against the running container:

```sql
SELECT CASE WHEN CAST('00000000-0000-0000-0000-000000000001' AS uniqueidentifier)
               > CAST('ffffffff-ffff-ffff-ffff-000000000000' AS uniqueidentifier)
            THEN 'LAST 6 BYTES DOMINATE' ELSE 'FIRST BYTES DOMINATE' END;
-- LAST 6 BYTES DOMINATE
```

So a clustered index on a v7 GUID primary key fragments exactly as a v4 GUID would. This
matters because spec §1 targets 10 million `Ticket` rows and 200 order commits/s.

The IDs themselves are still the right choice (externally safe, client-generated, which the
outbox and saga patterns need). Only the *clustering* rationale is wrong. Options are in the
question put to the maintainer; resolution to be recorded as an ADR.

## Resolved: organization provisioning is a control-plane operation

**Status: resolved 2026-12-19. See
[ADR 0002](design/adr/0002-organization-provisioning.md), accepted and implemented in `f47fc87`.**

Resolution, as built:

- Provisioning runs through `--seed` on the API, which provisions and exits without binding a
  port. A deploy-pipeline step becomes one caller of that switch rather than a second mechanism.
- The organization's identity comes from configuration (`Seed:OrganizationId`), not a compiled-in
  constant, which would have pinned every environment to the dev realm's `org_id`.
- `IPlatformScope` was **not** needed. `PlatformTenantContext` narrows the query filter to the
  organization being provisioned instead of bypassing it, so the filter matches the row being
  written — strictly safer than an escape hatch. The hatch is deferred to M4, where the outbox
  dispatcher provides a real cross-tenant caller to design it against.

Verified at the time: the first `--seed` run provisioned the organization and its audit row, and
a second run was a no-op.

The original finding, for the record. Committed on branch
`docs/adr-0002-organization-provisioning` (`976852c`), branched from `main` so it stayed out of
PR #1.

Organization creation cannot take the path every other use case takes: there is no `org_id`
claim to scope by, the global query filter on `Organization` hides the table from itself, and
the claim lives in Keycloak rather than SQL Server, so neither system alone constitutes an
organization existing.

The ADR proposes: provisioning is never exposed under tenant authentication; Phase 1 seeds the
single organization out of band through `Organization.Create`; and cross-tenant access gets
one sanctioned, greppable escape from the query filter rather than scattered
`IgnoreQueryFilters()` calls.

Verified against the running stack on 2026-12-16 — the premise is not theoretical:

```
Ticketing tables: __EFMigrationsHistory, AuditEntries, IdempotencyRecords,
                  Organizations, OutboxMessages, Venues
Organizations = 0
Venues        = 0
```

The schema is live and empty, while both dev users' tokens carry
`org_id = 0194a1b2-c3d4-7000-8000-000000000001`. Until something seeds that exact
organization, every tenant-scoped query M2 writes returns zero rows with no error and no log
line.

**Related, and surfaced by the same reasoning:** the outbox dispatcher in `Ticketing.Worker`
must read `OutboxMessage` rows across all tenants, but they are filtered by organization
(`TicketingDbContext` line 70). Background work that legitimately runs outside a tenant is the
same problem as provisioning, so M4 depends on the same escape hatch. Not yet implemented —
the worker is still a placeholder.

## Open questions

From spec §14, still unresolved.

- **Hosting target** for staging and production (home server, Azure, other). Needed by M6.

Resolved:

- **Tax handling scope** — answered 2026-12-19: **a tax-service integration**, behind an
  `ITaxCalculator` port, with the configured-rate adapter kept as the fallback and test
  implementation. M3 is unblocked.
  [ADR 0005](design/adr/0005-tax-calculation-behind-a-port.md). Two sub-questions remain and are
  listed below; neither blocks M3.

Raised during M2, for the maintainer:

- **The framework's own 401 and 403 are bodyless.** `GET` with no token answers `HTTP/1.1 401`
  with `Content-Length: 0` — the stock `JwtBearer` challenge — and a valid token with the wrong
  role answers a bodyless 403 from the authorization middleware. CLAUDE.md's API conventions
  require RFC 9457 with `code` and `traceId` on errors, so the two disagree. Flagged rather than
  changed, because deciding whether a challenge counts as an error response is the maintainer's
  call. Every business error does carry the body, and so does the disabled-user 403, which
  `UserStatusMiddleware` writes itself for exactly this reason. Closing the gap generally means
  an `IAuthorizationMiddlewareResultHandler`, which is a small change whenever it is wanted.
- **The clustering rationale in CLAUDE.md and spec §3** is still misleading for SQL Server, as
  recorded under ADR 0001 below. Unchanged unilaterally: CLAUDE.md is the maintainer's document.

Raised by the tax decision, for the maintainer ([ADR 0005](design/adr/0005-tax-calculation-behind-a-port.md)):

- **Spec §7 contradicts the decision.** Stage 7 reads "Phase 1 uses configured rates; a
  tax-service integration fits behind the same stage later", while §14 presented the same thing
  as open. The maintainer settled it in favour of the integration, so §7 should be amended.
  Flagged, not edited: the spec is the maintainer's document.
- **Which tax provider.** No package is added until this is answered. Avalara, TaxJar and Stripe
  Tax differ in whether they expect to own the transaction record, which decides whether they can
  sit behind a pure calculation port at all.
