# Progress

Current state of Phase 1. Updated at the end of every work session (CLAUDE.md).
Spec: `docs/design/phase1.md`.

## Resume here

Stopped on 2026-12-30. Phase 2 step 5 is built and merged (PRs #30 to #34). Nothing is half-built.

**Since then, on branch `fix/stuck-drain`:** the stuck drain is fixed in code, and **the automatic shard controller was
removed** on the maintainer's decision — a person controls the databases now, through `Ticketing.ShardOps`
([ADR 0028](design/adr/0028-shards-are-controlled-by-a-person.md)). Step 4 below says what was kept and why.

**Also since then, on branch `feat/organization-interface`:** both user interfaces were built, on the maintainer's
decision ([ADR 0029](design/adr/0029-the-interfaces-are-blazor-clients-of-the-api.md)). `Ticketing.Admin` administers an
organization; `Ticketing.Store` is the storefront; `/api/v1/catalog/*` is the shopper-readable catalog that neither
could work without; `Ticketing.Contracts` holds the records every side exchanges; and the API, which had no CORS
configuration at all, now has one. **Neither interface can take money yet, and neither is deployed** — see
"The interfaces" below for what was deliberately left out.

How organizations are sold to and onboarded is decided but mostly unbuilt:
[ADR 0030](design/adr/0030-organizations-are-provisioned-by-the-platform-and-their-people-come-from-their-own-provider.md)
supersedes ADR 0002's decision 2.

**Also since then, on branch `feat/platform-plane`:** the first piece of ADR 0030 is built — the
**platform plane**, which reads every organization on the deployment and writes nothing
([ADR 0031](design/adr/0031-the-platform-plane-reads-every-organization-and-writes-none.md)). See
"The platform plane" below. **Provisioning itself is still unbuilt**, and the rest of ADR 0030 —
the `org` command, SSO federation, SCIM, impersonation, offboarding — with it.

**Next, in this order:**

1. **Fix: emptying a database can get stuck.** With about 300,000 orders in the target database, moves to it ran out of
   time while the two copies were compared, and the move was asked for again and again (`tests/load/README.md`, "Moving
   events while they sell"). Two parts, **one of them done 2026-12-30**:
   - [x] **The comparison no longer runs whole inside the pause.** It runs once before it, where it may take as long as
         it likes, and the pause compares only what was copied after that. A failed move also waits twice as long before
         each further attempt. ADR 0024 records both, and the window the pause can no longer see: a target row damaged
         after the first comparison that then never changes. **Not measured on a server** — only the suite proves it,
         which is what the M4 Stripe run and the step 5 load test both showed is not the same thing.
   - [ ] Find out why SQL Server keeps only about 1 GB of data in memory there, although it may use 6.5. The same thing may
         explain why orders are slow in a database with 370,000 of them. **Needs a server**, which is why it is still open.
2. **Measure again:** 300,000 or more orders in one database, with the worker running, and four databases once
   all events have moved. **This is now also what proves the fix above**: a move back into a database of that size has to
   finish, and the pause has to stay under 5 s.
3. **Step 6, splitting a very popular event** (`docs/design/phase2-scale-out.md` section 6). Write the plan first.
   **To decide before it:** at most 8 parts per event, with a waiting room? That is the recommendation.


**Also open:** an exchange that is killed at the wrong moment leaves units counted as sold without a ticket (step 5,
part 2 below). For step 5, parts 3 and 4 were not tested with `TICKETING_TEST_SHARDED=1`, and part 5 only with a sample.

**Found 2026-12-31, and it is the next thing worth fixing: `TICKETING_TEST_SHARDED=1` is red on `main`.**
34 of 1,171 tests fail there, measured on `main` at e4a5cae with nothing of this session's work in the tree.
The ordinary suite is green — 1,179 of 1,179 — so CI does not see this; only the three-database run does.

Every failure is the same one, and every failing test is one that creates a product:
`POST /api/v1/products` answers 500 from `ShardDirectory.PlaceAsync`, on
`Violation of PRIMARY KEY constraint 'PK_SliceOwnership' ... duplicate key value is (58)`. The slice number
comes from the control database's `Slices` identity, and the shard it is placed on already owns that number —
so the two halves of placement disagree about which numbers are spent. `SlotsEndpointTests`,
`TicketTypesEndpointTests`, `ProductsEndpointTests`, `AuditEndpointTests` and `CatalogEndpointTests` are the
classes affected, which is simply the list of classes that create one.

**Not diagnosed further, deliberately.** `DatabaseFixture` resets nothing between tests, so the obvious
explanation — a cleanup that reseeds the control database's identity while the shards keep their ownership
rows — is not the explanation, and the real one needs an afternoon rather than a guess. What is known is that
it predates the platform plane and is not caused by it.

**Test servers.** The FABRIC reservation at CERN ends 2026-12-31 06:49 UTC, and the one in Michigan ended on 2026-12-30.
Both are left to expire, so load tests need new servers: `fabric/README.md`, then `kubernetes/README.md` with `pool`.
Set `ShardOps__IntervalSeconds` to 10 in the ConfigMap `ticketing-shardops` for the tests, so that a move asked for by
hand begins promptly; the settings that paced the planner are gone with it. Ask for the moves the test needs with
`dotnet Ticketing.ShardOps.dll move <event> <database> --why ...`. If ssh says that the FABRIC gateway's
host key changed, do not accept it; `fabric/README.md` explains `FABRIC_BASTION_ADDRESS`.

**Only on the maintainer's computer,** in `fabric/.local` (ignored by git): `step5-evidence` has the controller's log and
the database's figures from the stuck move, and `step5-tools` the helper scripts of the load test. Their paths point to
a temporary folder and have to be changed.

## The platform plane

Started 2026-12-30 and finished 2026-12-31, on branch `feat/platform-plane`. The first piece of
[ADR 0030](design/adr/0030-organizations-are-provisioned-by-the-platform-and-their-people-come-from-their-own-provider.md)
to be built, and the one it called for first: decision 4 said `IPlatformScope` "has to exist now".
Every decision taken while building it is in
[ADR 0031](design/adr/0031-the-platform-plane-reads-every-organization-and-writes-none.md).

**Built:**

- `GET /api/v1/platform/organizations`, and its `/venues`, `/products` and `/products/{id}/slots`.
  Four reads, no writes, and no write is coming: provisioning belongs to ADR 0030's privileged
  command, and a platform operator changing a tenant's data would be doing it outside that tenant's
  audit trail.
- `IPlatformScope`, the sanctioned cross-tenant reader ADR 0002 decision 3 deferred. One interface,
  one implementation, one registration — the whole cross-tenant surface is reviewable as a set.
  Products and slots are read from **every** database, because an event that moved shard still
  belongs to its organization (ADR 0017), and each row carries the shard's name: "which database is
  this customer's event on?" is a question only this plane can answer.
- `PlatformAdmin`, in a `PlatformRoles` class of its own rather than in `Roles`, so it is not an
  `AppUserRole` and nothing in a tenant's own administration can hand it out. `OrgAdmin` is refused.
- The console: one page in `Ticketing.Admin`, listed last and shown to nobody else. Not a third
  application, for the reasons in ADR 0031 decision 6 — and to be reconsidered if this plane ever
  writes.
- `platform@ticketing.local` / `platform` in the development realm.

**Tested:** `PlatformEndpointTests`. The feature — a platform caller sees organizations it is not a
member of — plus the three things this endpoint is capable of breaking: an `OrgAdmin` gets 403, no
token gets 401, and a guessed product id under the wrong organization returns empty rather than the
row. One of those tests is a grep: it fails the build if any file in `Ticketing.Api` calls
`IgnoreQueryFilters` itself.

**Fixed while finishing it on 2026-12-31:** the slot figures read one of the slot's inventory pools
instead of all of them, so a slot with a channel allotment was reported as smaller than it is — and
with no ordering to say which pool came back first, it could have shown the allotment's numbers as
the whole slot's. They are summed now, which is the slot's real capacity because an allotment is
carved out of the shared pool and never added to it. `ListSlots_WhenASlotHasAChannelAllotment_
ReportsTheWholeSlot` pins it.

**Known, and recorded rather than smoothed over:**

- **The development realm grants the platform role beside the organization roles**, in the one realm
  there is. ADR 0030 decision 4 wants it in a realm the tenants do not administer, which needs
  Keycloak Organizations (decision 2) and is not built. Nothing in the tenant API can grant the
  role; a realm administrator for the tenant realm could.
- **The twenty-odd other `IgnoreQueryFilters` calls are untouched.** They serve the outbox, the
  reconciler and the cross-shard tasks — work with no request and so no tenant. ADR 0002 decision 3
  hoped one reader would gather them; gathering them is its own change. What is true today is about
  reachability: a cross-tenant read *on a request path* goes through `IPlatformScope`.
- **The plane shows no money.** Orders and payments read the reporting database (ADR 0021), which is
  deliberately not wired in: a cross-tenant revenue view is a bigger decision than a catalog view.
- **The page has never been opened in a browser**, for the same reason as the rest of
  `Ticketing.Admin` — there is no component-testing package and adding bUnit is the maintainer's
  decision.
- **Four of the eight new tests fail under `TICKETING_TEST_SHARDED=1`** — the four that create a
  product, for the reason in "Resume here" above, which is red on `main` too. The ordinary suite,
  which is what CI runs, is green at 1,179 of 1,179.

## The interfaces

Started 2026-12-30 on branch `feat/organization-interface`, against spec section 2's non-goal, which the maintainer
lifted. Decisions, and the reasoning for each, are in
[ADR 0029](design/adr/0029-the-interfaces-are-blazor-clients-of-the-api.md).

**Built:**

- `Ticketing.Contracts` — every record the HTTP surface exchanges, referenced by the API and by both
  interfaces so neither can drift from it. The amendment to ADR 0029 explains why it may reference
  `Ticketing.Domain`: the enums that travel on the wire are domain types by ADR 0006's decision, so
  the original rule forbade sharing any real contract.
- Cross-origin access in the API: one policy, named origins only, validated at startup, `UseCors`
  placed before authentication and before the rate limiter. There was none at all before this, so
  no browser could have called the API.
- `Ticketing.Admin` — the organization interface, Blazor WebAssembly. Signs in through Keycloak with
  PKCE, then: products with their slots and ticket types, publishing and archiving, partners with
  credentials and webhook deliveries, the organization's people and their roles, and the sales
  report.
- `/api/v1/catalog/*` — published products, their coming dates and the tickets on sale, readable by
  a caller with no catalog role at all. `ProductsController` and `SlotsController` are gated whole
  on `ProductManager`, so before this a shopper could not read the catalog in any way. The
  published-only rule lives in `CatalogService`, not in the controller.
- `Ticketing.Store` — the shopper interface, a server-rendered Blazor Web App. A confidential
  client: the visitor carries no token, so the storefront holds the channel's credentials and calls
  the API on their behalf. `ChannelTokenHandler` fetches that token once and renews it a minute
  before expiry, under a semaphore so a cold storefront at an on-sale does not send one token
  request per visitor.

**Verified by hand on 2026-12-30, not only by the suite:**

- A token from the real realm for `admin@ticketing.local` through the real `ticketing-web` client
  returns the seeded `organizationId` and the `OrgAdmin` role from `/api/v1/whoami`, with the
  cross-origin headers for `http://localhost:5000` on the answer, and Keycloak accepts the redirect
  to `http://localhost:5000/authentication/login-callback`.
- The storefront was run against the live API with a real published product and rendered it: "An
  Evening of Jazz", at the Riverside Theatre, three dates shown as **19:30 New York local** from the
  `00:30Z` instants stored — so the venue time zone is applied, which is the part that puts a buyer
  on the right evening.
- The storefront refuses to start without `Store:ClientSecret`, which is what `ValidateOnStart` is
  for.
- **The dev database needed `dotnet ef database update` first.** It predated the Phase 2 migrations
  and every write failed with `Invalid column name 'SliceId'`.

**Not done, and deliberately:**

- **Buying.** Both interfaces stop short of a basket: the storefront lists what is on sale and what
  it costs, and cannot place a hold or take payment. Carts, checkout and the Stripe adapter all
  exist behind the API and are tested; what is missing is the shopper-facing flow on top of them,
  which needs its own ADR for the payment surface — a public page that collects card details is a
  compliance question before it is a UI one (invariant 6: no card data ever reaches this system).
- **The rendered pages of `Ticketing.Admin` have never been opened in a browser.** There is no
  component-testing package in this repo and adding bUnit is the maintainer's decision, so the
  interface is covered by the API tests beneath it, by `CrossOriginTests`, and by the token handler's
  own tests — not by anything that renders a component.
- **Neither interface is deployed.** There is no Dockerfile and no Kubernetes manifest for either;
  `kubernetes/` still describes the API, the worker and `shardops` only.
- Organization provisioning itself: [ADR 0030](design/adr/0030-organizations-are-provisioned-by-the-platform-and-their-people-come-from-their-own-provider.md)
  records the decisions — one privileged command that provisions both halves and verifies them,
  then SSO federation through Keycloak Organizations, then SCIM. **Its decision 4 is now partly
  built** (see "The platform plane" above); the command, federation and SCIM are not.

**Found while doing this, unresolved:** of 119 schemas in `openapi/v1.json`, only two carried any
description, because those were the only response types declared inside `Ticketing.Api`; a referenced
project's XML comments reach the generator's cache but not the schema. CLAUDE.md requires the OpenAPI
document to be complete, so for schemas that has been quietly untrue since M2. Moving
`WhoAmIResponse` took it from two to one. Fixing it for all 119 is its own change.

## Current milestone

**M6 Channels and readiness** — **complete 2026-12-28.** All eight slices are built and tested. The load
tests and a full test day ran on FABRIC. One target is not reliably met: p95 in the 500 orders/s burst
(300 ms), which the maintainer accepted for this hardware. Detail below.

**M5 Tickets and after-sale** — **complete 2026-12-22.** All 8 slices. Issuance, signed barcodes,
online redemption, refunds, voids, exchanges, the offline manifest and batch upload, and slot
cancellation. The exit criterion — buy, scan once, reject the second scan, refund or exchange
before use — has a passing test for every step.

**M4 Orders and payments** — **complete 2026-12-21.** Both exit criteria met: every spec section 9
failure row has a passing test, and an end-to-end purchase ran against live Stripe test mode.
Getting that second one to pass took fixing three critical defects the suite had declared correct
(see below).

### Next, after M6

[`docs/design/phase2-scale-out.md`](design/phase2-scale-out.md) is the design for learning what 10,000
orders/s needs. Section 12 lists the decisions still open.

- [x] **Step 1, routing (2026-12-28).** Events are spread over several databases; IDs say which slice they
      are in and a directory says where the slice is. Configured with `Shards:<name>`; with none, everything
      stays in one database. The four departures from the design are in
      [ADR 0017](design/adr/0017-ids-name-their-slice-and-events-live-on-shards.md), agreed by the
      maintainer. `ShardedSalesTests` runs the sales flow on three databases, and
      `TICKETING_TEST_SHARDED=1` runs every other integration test with three.
- [x] **Step 2, Kubernetes on FABRIC (2026-12-28).** The Phase 1 load tests give the same results
      (`kubernetes`, `tests/load/README.md`). It took a site with fast disks: at the first one, all four
      database servers shared a slow one.
- [x] **Step 3, 1, 2 and 4 shards (2026-12-28).** 200, 400 and 800 orders/s within the target, with databases
      of 4 cores. At full speed four shards do 91% of four times one; the goal was 80%.
- [x] **User status remembered for up to 60 seconds in each API instance (2026-12-28).** Four shards went from 800
      to 900 orders/s within the target. The ceiling stayed at about 1,100/s: the databases' 4-core limit.
- [x] **What limits four full-size shards (2026-12-28).** The API servers' CPU: 3, 4 and 5 servers did at most about
      1,090, 1,320 and 1,570 orders/s.
- [x] **Redis, RabbitMQ and the control database alone at 10,000 orders/s (2026-12-28).** One Redis carries it
      with its core full. One RabbitMQ carries checkouts, not paid orders too. The control database is fine.
- [x] **Why orders become slow with 250,000 or more in each database (2026-12-29).** The data no longer fits in
      memory (`tests/load/README.md`, "Slower with fuller databases").
- [x] **Databases stay fast for longer (2026-12-29).** Orders stay within the target up to about 600,000 in each
      database instead of 250,000, also while old idempotency records are deleted
      ([ADR 0018](design/adr/0018-keep-databases-fast-when-they-outgrow-memory.md)). Stop the API and the worker
      for the migration.
- [ ] **Later: move finished events out of the busy databases.** Past 600,000 orders they become slow again.
- [ ] **Step 4, orders across shards** ([ADR 0019](design/adr/0019-orders-across-shards-are-finished-by-tasks.md)),
      in four pull requests:
  - [x] **1. Paying (2026-12-29).** Pricing, checkout, payment and expiry of an order whose events are on several
        databases. `SplitOrderTests` stops the process before and after every command and commit.
  - [x] **2. Refunds, voids and cancelled events (2026-12-29)** for these orders
        ([ADR 0020](design/adr/0020-refunds-across-shards-take-the-tickets-first.md)), and the daily stock check.
        `SplitAfterSaleTests` stops the process at every point here too. Also fixed, for every order:
        - refunding a ticket twice paid twice, if the order had other tickets;
        - voiding a ticket twice returned two units, which could oversell the event;
        - an order paid after its cancelled event was cleaned up kept a valid ticket and was never refunded;
        - refunds, voids and cancellations returned units before the ticket change was saved.
  - [x] **3. Exchanges between databases, and mixed carts (2026-12-29)**
        ([ADR 0022](design/adr/0022-exchanges-across-shards-take-the-new-units-first.md)). `POST /carts/{id}/items`
        accepts events from any database. Tickets for events in different databases are exchanged one event at a
        time. Also fixed: an exchange into a ticket sold in another currency compared the two amounts as if they
        were the same; it is refused now.
  - [x] **4. The reporting database (2026-12-29),** built before part 3 so that no report is ever incomplete
        ([ADR 0021](design/adr/0021-lists-and-reports-read-a-copy-of-every-shard.md)). Order lists and reports read
        a copy of every database, a few seconds behind. Also fixed: with several databases, the order list left out
        the payment of orders outside the first one. **Installations with several databases need
        `ConnectionStrings:Reporting` from now on** (README, "More than one database"). Checked with 369 unit and
        718 integration tests, and with the real worker on four databases and the application's own login. Not
        yet run on FABRIC.
- **Phase 2 step 5 (move events, add and remove databases)** is five pull requests.
  - [x] **1. Ownership check (2026-12-29)** ([ADR 0023](design/adr/0023-a-database-checks-that-it-owns-an-event.md)).
        A database refuses to write, and hides, events it does not own. Nothing moves yet.
  - [x] **2. Mover (2026-12-29)** ([ADR 0024](design/adr/0024-moving-an-event-between-databases.md)). An event moves to
        another database while it sells, and a move that is stopped anywhere is finished or undone. So far only
        tests start one. With 100,000 orders it took 84 seconds on a laptop, 3.1 of them with buyers waiting.
        Open, and older than this: an exchange within one database that is killed between converting the hold
        and saving leaves those units counted as sold with no ticket. The stock check reports it.
  - [x] **3. Adding and emptying databases (2026-12-30)** ([ADR 0025](design/adr/0025-databases-come-and-go.md)).
        A database can be created, filled, emptied, backed up and deleted while the API and the worker run. Deleting
        needs a person's approval.
  - [x] **4. Controller (2026-12-30), then removed the same day**
        ([ADR 0026](design/adr/0026-the-controller-decides-from-the-sales-calendar.md), superseded by
        [ADR 0028](design/adr/0028-shards-are-controlled-by-a-person.md)). It was built, it ran on FABRIC and it
        worked. It was then removed on the maintainer's decision: moves are days apart and each one makes buyers wait
        seconds, there are at most eight databases, and a person can hold that against a sales calendar. The stuck
        drain showed the shape of the risk — a loop that could act but had no way to notice that acting was failing.
        **What is left is `Ticketing.ShardOps`**, the same privileged program with the planner taken out: it carries
        out what an operator asks (`list`, `add`, `drain`, `resume`, `move`, `approve-removal`) and decides nothing.
        Publishing a product can still say how many orders per second to expect; it is now shown to a person rather
        than acted on.
  - [x] **5. The same on FABRIC, with the load test (2026-12-30)**
        ([ADR 0027](design/adr/0027-one-sql-server-per-shard-on-kubernetes.md), `tests/load/README.md`). Every
        database is a SQL Server of its own, started on Kubernetes. Events moved while they sold, with
        no order lost, nothing oversold and at most 4.4 s of waiting. Fixed on the way: moves slowed all orders down;
        the worker's sweep of lapsed holds locked many events at once and stopped their sale for seconds; the counting
        of orders on an overloaded database. **The run itself still stands** — what it proved about the mover under
        load is a property of the mover. What it proved about a program choosing the moves well is no longer about
        anything in the tree; a person chooses them now.
        **Emptying a database could get stuck; fixed in code 2026-12-30, not yet measured** (see "Resume here").
        Also open: a move rarely finishes on a database that is already overloaded, and the sweep fix was not measured again on
        a database with 370,000 orders, where orders were also slow without the worker.

### M6 progress

- [x] **Channels (spec §8).** The route to market a sale arrives through. Until now `channel_id`
      was an unvalidated GUID from the token that nothing resolved; it is now a configured
      aggregate with a type, payment mode, catalogue, sales-window offset, per-order cap, hold
      override, rate-limit tier and status.

      Two settings deliberately *not* restated here: dedicated inventory is M3's allotment on
      `InventoryPool`, and channel price overrides are pricing stage 2 as a channel-scoped
      `PriceRule`. Duplicating either would give an operator two places to set one thing and
      nothing to say which wins.

      Where each rule is enforced follows from what the caller knows. Suspension is checked only
      when a cart opens — a buyer part-way through checkout already holds inventory and may have
      money moving, so refusing them strands both. The catalogue and sales window are checked on
      the hold path, before the conditional statement, so a refusal never takes units and gives
      them back. The per-order cap is checked on the cart against the basket the line would make,
      because on the hold path it would see one line and wave a larger basket past.

      A channel is created `Suspended`: §12.6 makes activation the last onboarding step, after
      credentials and a webhook exist, which cannot be enforced if creating one also opens it. A
      partner channel defaults to listed-only and so sells nothing until configured; a first-party
      one defaults to the whole catalogue.

      **Known cost: the hold path gained a query.** Resolving the caller's channel is one indexed
      lookup on `(OrganizationId, Id)` per hold, on the hottest path in the system. The
      1,000-parallel-holds test still passes and invariant 1 is untouched — the check happens
      strictly before the conditional statement — but spec §1 targets 200 order commits a second
      and this is a round trip none of them used to make. Spec §13 caches the catalogue for 60
      seconds for exactly this kind of read, and the channel policy is a better candidate than
      most: it changes rarely and is read constantly. Not done here because the k6 run is what
      should decide whether it is needed, and that run has not happened.

      **Two defects the tests found rather than reading did.** The owned catalogue collection
      never persisted: `ProductId` is a `Guid` in the key, so EF's convention marked it
      store-generated on add, discarded the id the caller set and inserted nothing — the catalogue
      read back empty while looking correct in memory, and the only symptom was a refused basket
      several layers away. `ValueGeneratedNever` fixes it and `ChannelPersistenceTests` pins the
      round trip at the `DbContext` level. Separately, three allotment tests minted tokens naming
      channels with no row; they passed before because nothing resolved the claim. ADR 0007 one
      level down — the tokens described a state no deployment has.

- [x] **Partner onboarding (spec §12.6).** Steps 1 to 6. The partner is the commercial record,
      kept apart from the channel (selling configuration) and the credentials (at the provider),
      because the three are changed by different people at different times.

      Credentials are provisioned for real rather than stubbed. ADR 0004 settled this when it
      refused to answer 201 to an invitation nobody received: a local table of secrets that
      nothing authenticates against is the same mistake, because tokens come from Keycloak. So
      `IPartnerCredentialProvisioner` has a Keycloak admin adapter creating the client shape the
      realm's own `ticketing-partner` uses — confidential, service accounts, hardcoded `org_id`,
      `partner_id` and `channel_id` claims — and an in-memory fake for tests, selected by
      configuration exactly as the payment gateway is. `Keycloak:Enabled` is an explicit switch,
      because treating a missing section as "use the fake" is how a production host ends up
      issuing credentials nobody can authenticate with.

      The provider is called before anything commits locally. The other order leaves a partner
      that reads as credentialed with nothing that can authenticate — and since activation only
      checks that the record exists, the operator would then take it live. The reverse failure is
      accepted deliberately as the lesser one: a rotation that commits nowhere locks the partner
      out until somebody rotates again, which is visible and fixable.

      Two kinds of secret, handled differently on purpose. A client secret is only ever verified,
      so it is hashed at the provider and never stored here. A webhook secret has to compute the
      `X-Signature` HMAC on every delivery, so it must be recoverable: `ISecretProtector` wraps it
      with AES-GCM under the master key ADR 0008 already configures, so a key vault later replaces
      one thing rather than two. `TicketSigner` keeps its own inline wrapping; changing how issued
      signing keys are stored is not something to do in passing.

- [x] **Rate limiting (spec §5).** The policy table on the built-in ASP.NET Core limiter with the
      counter moved out of process, which is the maintainer's choice over a third-party limiter
      package. Counters have to be shared or the limit means nothing: two instances each counting
      to 600 lets a client make 1,200 requests a minute. A fixed window advanced by one Lua script
      so the increment and the check are one atomic step, for the same reason inventory is
      (invariant 1).

      **Three things are not quite the spec table, each stated rather than smoothed over.**
      `redeem` is 50 permits per second rather than 20/s with a burst of 50, because a fixed window
      cannot express both numbers. `reports` applies a rate where the spec asks for 2 *concurrent*
      requests — a concurrency limit needs a lease held for the request's lifetime and released on
      disconnect, which is a different shape and is **outstanding**. And `X-Forwarded-For` is
      ignored, so the anonymous policy partitions on the connection address: trusting that header
      before `ForwardedHeaders` is configured would let any anonymous caller pick their own
      partition and defeat the limit entirely. Also **outstanding**.

      Payment webhooks are exempt. A provider bursts past 60/min after an outage and a 429 is
      indistinguishable to it from this service being broken, so the backlog would grow faster than
      it drained; signature verification and the inbox's unique index are the real protection.

      The synchronous acquire path always reports failure, because blocking on Redis from the
      request thread is forbidden. That is only correct while the middleware falls through to the
      async path, so a test asserts the fall-through rather than trusting it — without it a
      framework change would refuse every request.

- [x] **Outbound webhooks (spec §8).** Deliveries come from the outbox through the worker, which
      keeps invariant 5 intact: nothing calls a partner inside a request. A row per subscriber per
      event, so each retries on its own schedule and one slow endpoint cannot hold up everybody
      else's.

      What makes a repeated fan-out harmless is the unique index on
      `(PartnerId, OutboxMessageId)`, rejecting the duplicate at the database exactly as the inbox
      does for provider events. `OutboxMessage.WebhooksFannedOutAt` is only a watermark to bound
      the scan, and the distinction matters: if the column were the guard, a crash between the
      inserts and the update would send every subscriber a second copy. A test clears the watermark
      on purpose to prove the index carries the weight.

      Deliverable events are an allow list, not everything the outbox carries — publishing it
      wholesale would turn every internal event name into a public contract that cannot be changed.
      The signature covers timestamp, event id and body as `{t}.{id}.{body}`, because signing the
      body alone lets anyone who captured one delivery replay it forever. Each delivery carries its
      own event id, not the outbox message's, so two subscribers' copies do not look to a receiver
      like a retry.

      Retry doubles from a minute, caps at an hour, and gives up 24 hours after creation —
      measured in elapsed time rather than attempts, because a subscriber that was down all night
      and one that refused thirty times in a minute are different situations. The HTTP handler
      itself does not retry: the row is what survives a restart and what an admin can replay.

- [x] **Reports (spec §12.7).** Sales, refunds and voids, redemptions, inventory utilization and
      partner statements, read from daily rollups so no report competes with checkout.

      **The rollups are recomputed from source rather than incremented from events**, which departs
      from the letter of §12.7 and is the main decision in the slice. An increment is faster and
      permanently wrong the first time an event is missed or applied twice: the drift is silent,
      compounds, and the only thing that finds it is the nightly rebuild the spec already requires.
      One path instead of two removes the class of bug where they disagree and makes every pass
      idempotent — proved by a test that rebuilds three times and asserts the takings did not move.
      The cost is that a report is as fresh as the last pass rather than the last order, which is
      why `computedAt` is on the response: a figure that is merely stale must not look wrong.

      Each pass rebuilds three days because a refund or void lands against the day of the sale, so
      yesterday's figures change today. Days are venue-local: an 11pm sale in New York belongs to
      that evening's trading, not the next morning's because UTC had rolled over.

      Refunds are apportioned per refunded ticket rather than per refund, so money returns to the
      bucket its sale was counted in. Written as a CTE because aggregating over an outer reference
      is not legal T-SQL — the first version was, and SQL Server rejected it.

      Recorded as [ADR 0009](design/adr/0009-sales-rollups-are-recomputed-not-incremented.md),
      because it contradicts the spec and the spec is the maintainer's document.

      **Known gap: discounts, fees and tax are reported as zero.** The rollup has the columns and
      the sales report returns them, but the recompute writes zeros. Those figures live inside each
      order line's frozen `Breakdown` JSON (invariant 4), and shredding that JSON in the
      aggregation is a bigger piece of work than this slice. Gross and net are real and correct.
      Left in the response rather than removed, because a partner statement will eventually need
      the split — but anybody reading a discount total today is reading a zero that means
      "not computed", not "none given".

- [x] **Reconciliation (spec §12.7).** Three independent checks, each able to run when the others
      cannot. The payments check needed a new capability: `GetStatusAsync` can only confirm a
      payment this system already knows about, and the exception worth catching is the transaction
      it has no row for, so `IPaymentGateway` gained `ListSettlementsAsync` over Stripe's balance
      transactions. An unreachable provider means the check **did not run**: nothing is flagged and
      nothing resolved, because both would describe a comparison that never happened.

      Inventory compares each pool's `Sold` with the admissions that exist, but only for slots
      that have started — a pool still selling changes between the two reads, and crying wolf on
      every popular on-sale is how an alert gets ignored.

      Findings are rows, not log lines, and deduplicate on a fingerprint so a daily job updates one
      row instead of adding one a day; `occurrenceCount` climbing is the signal nobody is dealing
      with it. Re-detection reopens a resolved finding, because the case worth protecting against
      is somebody looking at a real problem, concluding it was fine, and being wrong.

      **One real defect found by running the full suite rather than by reading:** pairing
      settlements one-to-one threw on the first order with two partial refunds, taking the whole
      pass down for every tenant. Both sides are now summed per payment and direction, which is
      also the only comparison that means anything.

- [x] **Observability (spec §13).** Traces and metrics over OTLP, with the business counters and
      the backlog gauges. No new package: the OpenTelemetry packages were already pinned and
      unused, and `System.Diagnostics.Metrics` is in the base class library, so the Application
      layer takes no vendor dependency.

      The sold-out rate is derived from two counters rather than stored, because a stored ratio
      cannot be re-aggregated. Request-latency percentiles are computed by the backend from a
      histogram, not in process: percentiles cannot be averaged across instances. Tag cardinality
      is deliberately low — `organization_id` on every counter is the obvious next step and the
      wrong one.

      The backlog gauges live in the worker because only the process that drains a queue can
      honestly say whether it is keeping up. Each answers zero when it cannot read the database
      rather than throwing, since a callback that threw would take the business counters with it.

      Alert expressions for Azure Monitor are in `docs/design/observability.md`, each with its
      reason. The 5xx rule has a `total > 20` guard because one 500 out of three requests on a
      quiet night is 33% and means nothing; the inventory-drift rule has no threshold to tune
      because drift is always a bug.

- [x] **Production readiness (spec §14).** Complete 2026-12-28.

      Built: `openapi/v1.json` committed as the contract — all 63 paths, every §4 endpoint
      implemented and documented, which is §14's first done criterion met. Plus k6 scripts for
      every §1 target in `tests/load/`, container images for both hosts, and three new CI gates — a vulnerable-dependency scan that fails rather than warns, an
      OpenAPI contract-drift check against a committed `openapi/v1.json`, and a parallel job that
      builds both images. Plus the §13 security baseline the pipeline was missing: standard
      headers and the 1 MB request limit, set on the server so an oversized body is rejected
      before it is buffered.

      The load tests and the test day ran on FABRIC on 2026-12-27; items 1 and 2 below have the
      results.

#### Outstanding at the end of this session

Everything M6 leaves open, in one place, so none of it has to be rediscovered:

1. **The k6 load tests have run, and one target is not reliably met.** On FABRIC, 2026-12-27: reads,
   sustained orders, scans and oversell pass. In the 500 orders/s burst p95 was 204, 509 and 1,270 ms in
   three runs, against a target of 300 (`tests/load/README.md`). The maintainer accepted this as the limit
   of this hardware for Phase 1.
2. **The test day reconciles with no exceptions.** On FABRIC with Stripe
   in test mode, 2026-12-27: 300 orders with scans, refunds, exchanges, voids and a cancelled slot.
   Comparing Stripe's ledger with the database payment by payment, all 486 entries match. The scheduled daily check
   then ran on its own at 04:00 UTC on 2026-12-28 and recorded no findings: nothing oversold, no stock drift.
3. ~~`reports` rate limiting is a rate, not a concurrency limit.~~ **Fixed 2026-12-27.** Two at once per
   caller (ADR 0010, amended).
4. ~~`X-Forwarded-For` is not trusted.~~ **Fixed 2026-12-27**, once the ingress is listed under
   `TrustedProxies`. None is by default. The ingress address of each deployment has to be filled in.
5. ~~Discounts, fees and tax are reported as zero.~~ **Fixed 2026-12-27** (ADR 0009, amended).
6. ~~Reports use one time zone per organization.~~ **Fixed 2026-12-27.** Each venue uses its own days, and
   the reports take an optional `venueId`.
7. ~~`RequiresTaxReview` still has no report.~~ **Fixed 2026-12-27:** `GET /reports/tax-review`. Nothing
   sets the flag automatically yet, because no tax service is connected.
8. **Queue depth and SQL pool use are not instrumented.** The first needs RabbitMQ's management
   metrics, the second needs `OpenTelemetry.Instrumentation.Runtime`, which is not pinned.
9. **`Azure.Monitor.OpenTelemetry.AspNetCore` is not referenced.** Only needed if this is ever
   deployed to Azure; telemetry leaves over OTLP.
10. ~~The Keycloak admin adapter has never run against Keycloak.~~ **Fixed 2026-12-27.** Tests now create,
    use, rotate and revoke credentials on a real Keycloak 26.4. The realm was missing the admin client,
    and a new secret kept the old channel claim. Both are fixed.
11. **Channel resolution adds a query to the hold path** (see above), uncached pending the k6 run.

Found 2026-12-26 by reading the code while writing `README.md`. Items 12 to 16 were fixed the same
day on `fix/worker-safety-and-idempotency`, and 17, 18 and 22 on `fix/rabbitmq-outage`:

12. ~~Worker jobs take no lease.~~ **Fixed.** Every job derives from `LockedJobService`, which takes
    a `sp_getapplock` lock per pass (ADR 0012). Checked with two worker containers on one database and
    broker: 500 events were published exactly once, and when one worker was killed mid-run the other
    finished the rest, with one event published twice (at-least-once, as the ADR says).
13. ~~`OrderReconciler` can refund a healthy sale.~~ **Fixed.** Holds already converted for the order
    mean the sale stands, so it is confirmed. This also recovers an order whose webhook died between
    converting the holds and saving, which used to be refunded with its units left counted as sold.
14. ~~Refunds, exchanges and voids do not enforce `Idempotency-Key`.~~ **Fixed.** A request without
    one now answers 400, as the spec and the endpoint docs already said. Three faults in the shared
    filter were fixed with it: the key is now tied to the path as well as the body (two voids with one
    reason looked identical), replays send enums as names (ADR 0006), and a client hanging up no
    longer leaves its key claimed.
15. ~~The worker image cannot start.~~ **Fixed.** Confirmed by running it, then moved to the
    `dotnet/aspnet` base image. CI now starts the image.
16. ~~`/health/ready` fails when Redis or RabbitMQ is down.~~ **Fixed.** They report `Degraded` and
    answer 200, and Redis commands fail fast while it is disconnected (ADR 0011).
17. ~~RabbitMQ publishes without publisher confirms.~~ **Fixed.** Every publish waits for the broker's
    confirmation, for at most 10 seconds (ADR 0013).
18. ~~A broker outage abandons events.~~ **Fixed.** Only a refusal of the event itself uses an attempt
    (ADR 0013). Checked by running the old and new worker images through one outage: of 30 events, the
    old one lost 11 and the new one delivered all 30. Events abandoned earlier are left as they are.
19. ~~`ticket.exchanged` and `slot.changed` are never delivered.~~ **Fixed 2026-12-27.** Moving a slot also
    moves the entry window of tickets already sold; the original QR codes used to be refused.
20. ~~Webhook throughput defaults are below the spec §1 target.~~ **Fixed 2026-12-27.** 237 deliveries a
    second end to end on an 8 GB laptop, with four partners answering in 50 ms. Not measured in Azure.
21. **The inventory and promo-code load tests are intermittent on a small machine.** Three causes, found
    2026-12-27:
    - ~~The tests stalled themselves.~~ **Fixed.** The first of a thousand parallel tasks started the API
      host while the rest blocked every thread-pool thread, which starting the host needs. The host now
      starts first. Without that, thread stacks showed stalls of over 30 seconds; with it, none.
    - ~~A thousand callers queued for a hundred connections, for at most 15 seconds.~~ **Fixed.** The tests
      now allow 60. The test normally takes 2 to 3 seconds; why it sometimes pauses for over 10 is not known.
    - **Docker Desktop's port forwarding, still open.** It sometimes accepts a connection and never
      answers. The same code passed 3 of 8 runs through it and 9 of 9 when SQL Server was reached
      directly. Redis is affected too: a plain `PING` through it once got no answer in 5 seconds, and
      rate-limit tests fail when that happens. GitHub's Linux runners do not use it. If a test fails
      locally on "pre-login handshake" or an uncounted rate limit, run it again.

    A test also timed out saving to SQL while the disk was saturated. The test database no longer waits
    for the disk on each commit.
22. ~~The worker's backlog gauges never reported.~~ **Fixed.** `WorkerBacklogMetrics` was registered but
    nothing constructed it, so `ticketing.outbox.lag` and the others did not exist and their alerts
    could not fire. The worker now constructs it at startup. `ticketing.outbox.abandoned` was added.

Found 2026-12-27 while closing the items above:

23. ~~Webhooks went to every partner in the organization.~~ **Fixed.** They saw each other's sales and the
    organization's own. Events now go only to the partner concerned (ADR 0014).
24. ~~One unresponsive partner could stop everyone's webhooks.~~ **Fixed.** A timeout ended the whole pass,
    and all partners shared one circuit breaker. Each now has its own.
25. ~~Everybody signed in through the same app shared one rate limit.~~ **Fixed** (ADR 0010, amended).
26. ~~No API links a channel to a partner.~~ **Fixed:** `PUT /channels/{id}/partner`. A partner has one
    channel, because its token can only carry one. The link can be corrected until the channel has
    orders or the partner has credentials. Link first, then issue credentials.
27. ~~Exchanged orders count twice in sales reports.~~ **Fixed** (ADR 0009, amended). The daily
    reconciliation and the utilization report had the same fault: they counted surrendered tickets as
    live, so every exchange would have raised a false finding once its slot had started.
28. **An order paid at the same moment its slot is moved** could keep the old entry window. Not seen; found
    by reading the code.
29. ~~An exchange into a cheaper ticket does not refund the difference.~~ **Fixed.** It is recorded and
    sent like any refund, under the same role limit. It names no tickets and is not added to the
    order's refunded amount, because the order total has already come down by it.
30. ~~Slots with a channel allotment will raise false reconciliation findings.~~ **Fixed.** Tickets are
    now counted against the pool they were sold from. The same mix-up was worse on the way back: a
    refund, void, exchange or cancellation returned the unit to **every** pool of the slot, which could
    have oversold it. It now goes back to its own pool only.
31. ~~Every refunded order would raise a false payment finding.~~ **Fixed.** Reconciliation ignored a
    payment once any of it was refunded, while the provider still lists it.
32. ~~A refund cannot exceed the original payment.~~ **Fixed** (ADR 0015). A refund is split over the
    original payment and any exchange top-ups. Adds the `RefundPayments` table.
33. ~~A payment that arrives after its units are gone is refunded without a refund record.~~ **Fixed**
    (ADR 0015).
34. ~~An exchange top-up paid after its hold expired still issued the ticket.~~ **Fixed.** That oversold
    the slot. The money is now returned and the buyer keeps the original ticket. The same happens when
    the ticket was used, refunded or exchanged before the top-up was paid; two unfinished exchanges of
    one ticket could otherwise have issued two replacements.
35. ~~A lost top-up notification is not recovered.~~ **Fixed.** The worker asks the provider about
    exchanges left unpaid for ten minutes, and finishes those that were paid. After an hour unpaid, an
    exchange is cancelled. If the buyer pays later still, the money is returned.
36. ~~The documented deployment step could not create the database.~~ **Fixed** by using a migration bundle.
    A generated SQL script fails at `OutboxAudience`, because SQL Server checks a whole batch before
    running it and the column does not exist yet. In new migrations, wrap an `UPDATE` of a column added
    in the same migration in `EXEC(N'...')`.

37. ~~Every checkout scanned the `Payments` table.~~ **Fixed.** The index was led by `OrganizationId`, and
    the lookup does not filter on it. `Tickets` had the same index. Found by the load tests.

38. ~~The worker read the whole `OutboxMessages` table every second or two.~~ **Fixed.** Events partners
    never receive no longer wait for webhook fan-out, and both polling indexes are in time order.
39. ~~Placing or converting a hold created a table variable in `tempdb`.~~ **Fixed** with plain variables. The
    release, expiry and capacity statements still use one, and run far less often.
40. ~~The worker published events more slowly than a burst creates them.~~ **Fixed.** It saves once per batch
    instead of after every event (ADR 0013, amended).
41. ~~An order nobody paid for stayed `PendingPayment` for ever.~~ **Fixed.** Its units went back on sale, but
    the order was never expired, and the worker asked the provider about it every minute. Fifty of them
    would have filled every pass and hidden paid orders behind them. The payment is now cancelled at the
    provider once the holds have gone, then the order expires. Found by the test day; the existing test
    accepted either status.

Decided 2026-12-27: the deployment for the load tests and the reconciliation day will run on the fabric
testbed, not Azure.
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

#### Closed in M6: a refund left `Pending` by a crash now has something that retries it

The reconciliation job's stuck-refund sweep picks up any refund still `Pending` ten minutes after
it was committed and calls the provider again under the refund's own id, which is the provider's
idempotency key — so a refund that *did* reach the provider returns the same result rather than
paying twice. Anything the provider still refuses becomes a reconciliation finding, which is the
honest end state: money is owed and a person has to decide what to do. The original note is kept
below for the record.

#### Known gap (closed): a refund left `Pending` by a crash has nothing that retries it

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

At the end of M5: 715 tests green (274 unit, 441 integration), `dotnet build -warnaserror` clean,
`dotnet format` clean. The current count is at the end of the M6 section above.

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

### Was carried into M5

Deferred deliberately, each with the milestone that picks it up. All now done except the last,
which M6 also failed to pick up — see item 7 of the outstanding list above.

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
| M5 Tickets and after-sale | Complete 2026-12-22. Exit criterion tested end to end; known gaps recorded above. |
| M6 Channels and readiness | 7 of 8 slices done 2026-12-22. **Open:** the k6 load tests are written but unrun, so §14's two deployment-dependent criteria are not met. |

## Decisions made

Recorded here when small; as an ADR in `docs/design/adr/` when they shape the architecture.

| Date | Decision | Rationale |
| --- | --- | --- |
| 2026-12-22 | Hosting target is **Azure** | Maintainer's answer to the spec §14 open question. Decides what the alert expressions and the k6 run target. Telemetry still leaves over plain OTLP, so nothing in the code is Azure-specific; `Azure.Monitor.OpenTelemetry.AspNetCore` would remove one hop and is a package decision still to be asked for. |
| 2026-12-22 | Rate-limit counters are a hand-written Redis partition behind the built-in limiter | Maintainer's choice over taking `RedisRateLimiting`. The framework keeps its partitioning, middleware and metrics and only the counter moves, so there is no third-party code on the request path. A fixed window rather than sliding: sliding needs a sorted set per client and a member per request to buy fairness at a boundary nobody can observe. |
| 2026-12-22 | Sales rollups are recomputed from source, not incremented from events | Departs from the letter of spec §12.7. An increment is permanently wrong the first time an event is missed or applied twice, the drift is silent, and only the nightly rebuild the spec already requires would find it. One path removes the class of bug where the increment and the rebuild disagree, and makes every pass idempotent. Cost: a report is as fresh as the last pass, which `computedAt` on the response states outright. |
| 2026-12-22 | Partner credentials are provisioned at Keycloak for real, not stubbed | ADR 0004's precedent, applied: an endpoint must not answer 201 for an outward-facing action that did not happen. Tokens come from Keycloak, so a local table of secrets would authenticate nothing. The provider is called before anything commits locally, because the reverse order produces a partner that reads as credentialed, passes the activation check, and cannot authenticate. |
| 2026-12-22 | A webhook secret is encrypted, a client secret is hashed | They are used differently. A client secret is only ever verified, so a one-way hash is strictly safer. A webhook secret computes the `X-Signature` HMAC on every delivery, so it has to be recoverable; it is wrapped under the master key ADR 0008 already configures, so a key vault later replaces one thing rather than two. |
| 2026-12-22 | Webhook deliveries are one row per subscriber per event, deduplicated by a unique index | Each subscriber retries on its own schedule, so one slow endpoint cannot delay another's events. The unique index on `(PartnerId, OutboxMessageId)` — not the fan-out watermark — is what makes a repeated pass harmless: if the watermark were the guard, a crash between the inserts and the update would send every subscriber a second copy. |
| 2026-12-22 | Reconciliation reports "the check did not run" rather than guessing | A provider that cannot be reached must produce no exceptions rather than a list claiming every payment is missing. A false list is worse than no list, because Finance stops trusting it — the same reasoning the M4 reconciler uses when it changes nothing instead of guessing. |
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

Resolved:

- **Hosting target** — answered 2026-12-22: Azure; **changed 2026-12-27 to the FABRIC testbed**. The alert expressions in
  `docs/design/observability.md` are written for Azure Monitor and would need
  translating for another backend. Nothing in the code is Azure-specific; telemetry leaves over OTLP.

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
