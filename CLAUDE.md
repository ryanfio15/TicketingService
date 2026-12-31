# CLAUDE.md — Ticketing Core API

Generic ticketing backbone: create, sell, issue and validate tickets for anything with
limited capacity (events, tee times, showings, classes, reservations). Phase 1 is a
modular monolith in ASP.NET Core (.NET 10) designed to scale out horizontally.

## Source of truth

- **Design:** `docs/design/phase1.md` is the architecture spec. Read the relevant section
  before starting any feature. If code and spec disagree, stop and ask; don't silently pick one.
- **Progress:** `docs/progress.md` tracks the current milestone, what's done, and open
  decisions. Update it at the end of every work session.
- Build milestone by milestone (M1 → M6, see bottom). Don't start a milestone before the
  previous one's exit criteria pass.

## Commands

```bash
docker compose up -d                       # SQL Server, Redis, RabbitMQ, Keycloak
dotnet build -warnaserror                  # must be clean
dotnet test                                # unit + integration (Docker must be running)
$env:TICKETING_TEST_SHARDED = 1; dotnet test  # the same tests on three databases
dotnet test tests/Ticketing.UnitTests      # fast loop (every test there is Category=Unit)
dotnet format --verify-no-changes          # CI enforces this
dotnet run --project src/Ticketing.Api     # API at http://localhost:5070, docs at /docs
dotnet run --project src/Ticketing.Worker
# Organization interface on http://localhost:5000. That port, because the Keycloak realm already
# allows ticketing-web to redirect there; another one needs a realm change (ADR 0029).
dotnet run --project src/Ticketing.Admin --no-launch-profile --urls http://localhost:5000
dotnet run --project src/Ticketing.Store   # storefront at http://localhost:5002
dotnet ef migrations add <Name> -p src/Ticketing.Infrastructure -s src/Ticketing.Api
dotnet ef database update -p src/Ticketing.Infrastructure -s src/Ticketing.Api
```

Don't use `dotnet test --filter Category=Unit` for the fast loop. It runs against every test
project in the solution, matches nothing in `Ticketing.IntegrationTests`, and that project
then exits 8 ("zero tests ran"), failing the run even though every unit test passed.

`dotnet run` uses the first profile in `launchSettings.json`, `http`, which binds only
`http://localhost:5070`; `UseHttpsRedirection` has no HTTPS port to target and stays inert, so
plain-HTTP calls work. `--launch-profile https` adds `https://localhost:7276` and redirects.

Before every commit run, in order: `dotnet format`, `dotnet build -warnaserror`, `dotnet test`.
Never commit with failing tests or warnings.

## Shell: PowerShell only

This is a Microsoft stack and development happens in the Microsoft terminal. **Every command
is written for and run in Windows PowerShell 5.1** — the version installed on this machine
(`pwsh` 7+ is not installed; don't assume it).

This applies to all three of: commands committed to documentation in this repo, commands given
to the maintainer in chat, and commands Claude runs itself while testing. **Do not write bash,
POSIX sh or Git Bash commands.** Where a tool's upstream docs are bash-only, translate them.

PowerShell 5.1 specifics that break naive translation:

- Assignment is `$staff = ...`, never `STAFF=...`. A bare `NAME=value` is parsed as a command
  name and fails with `CommandNotFoundException`.
- `curl`, `wget` and `iwr` are **aliases for `Invoke-WebRequest`** and do not accept `-s`, `-X`
  or `-d`. Write `curl.exe` explicitly whenever real curl is meant.
- Prefer `Invoke-RestMethod` for JSON: it parses the response into an object. A hashtable
  `-Body` on a POST is sent as `application/x-www-form-urlencoded`, which is what the Keycloak
  token endpoint wants.
- `Invoke-RestMethod` **throws on 4xx/5xx and discards the response body**, and 5.1 has no
  `-SkipHttpErrorCheck`. To demonstrate an error response (problem details, 401, 409, 422) use
  `curl.exe -s -i` so the status line, headers and body are all visible.
- Line continuation is a backtick `` ` ``, not a backslash.
- No `MSYS_NO_PATHCONV=1`: that guard exists only because Git Bash rewrites container paths.
  In PowerShell, `docker compose exec` absolute paths pass through unchanged.
- `docker`, `dotnet` and `git` invocations are identical across shells; only the surrounding
  script syntax changes.

## Solution layout and dependency rule

```
src/
  Ticketing.Domain          entities, value objects, domain rules. NO external dependencies.
  Ticketing.Contracts       the records the HTTP surface exchanges. NO packages, and never a
                            reference to Application or Domain (ADR 0029).
  Ticketing.Application     use-case services, DTOs, validators, ports (interfaces)
  Ticketing.Infrastructure  EF Core, Dapper, Redis, RabbitMQ, Stripe, outbox; implements ports
  Ticketing.Api             controllers, auth, versioning, rate limiting, OpenAPI, middleware
  Ticketing.Worker          hold expiry, outbox dispatch, webhooks, reconciler, rollups
  Ticketing.Admin           the organization interface, Blazor WebAssembly. A client of the API
                            and nothing more: no connection string, no database, no rule it is
                            trusted to enforce (ADR 0029).
  Ticketing.Store           the shopper interface, a server-rendered Blazor Web App. A confidential
                            client: the visitor carries no token, so it sells under the channel's
                            own credentials (ADR 0029).
  Ticketing.ShardOps        carries out what an operator asks of the databases: adds, fills, empties and
                            deletes them, and moves events (ADR 0028). Decides nothing. Runs with
                            administrator rights, which is why it is not the API or the worker.
tests/
  Ticketing.UnitTests        Domain + Application, no I/O
  Ticketing.IntegrationTests Testcontainers (real SQL Server, Redis, RabbitMQ) + WebApplicationFactory
  load/                      k6 scripts
docs/design/                 design spec, ADRs (docs/design/adr/NNNN-title.md)
```

- Dependencies point inward: Api/Worker/ShardOps → Application → Domain. Infrastructure → Application.
  The interfaces point only at the contract: Admin → Contracts, and Api → Contracts. An interface
  that references Application would ship the use cases, and through them the entities, to the browser.
- Domain never references EF Core, ASP.NET, or any NuGet package.
- Modules (Catalog, Inventory, Pricing, Channels, Orders, Payments, Tickets, Admin, Reporting)
  are folders inside each project. A module calls another module only through its
  Application service interface — never another module's tables or repositories.

## Tech stack (pinned — ask before adding any package)

- .NET 10 SDK (pinned in `global.json`), C# latest, ASP.NET Core **controllers** (not minimal APIs)
- SQL Server 2022; EF Core 10 for writes/admin; **Dapper for hot paths** (holds, redemption, availability)
- StackExchange.Redis, RabbitMQ.Client (v7 async API), Stripe.net
- Asp.Versioning.Mvc + ApiExplorer, Microsoft.AspNetCore.OpenApi + Scalar.AspNetCore
- FluentValidation (manual validation in an action filter, not the deprecated auto-validation)
- Serilog.AspNetCore, OpenTelemetry, Microsoft.Extensions.Http.Resilience
- Tests: xUnit, Testcontainers, Microsoft.AspNetCore.Mvc.Testing, NSubstitute, Shouldly,
  Microsoft.Extensions.TimeProvider.Testing (`FakeTimeProvider`)
- Central package management: all versions live in `Directory.Packages.props`.

**Do not add:** MediatR, AutoMapper, MassTransit, FluentAssertions (all now commercially
licensed), Swashbuckle, Newtonsoft.Json, or any ORM besides EF Core/Dapper. Call application
services directly; map with hand-written extension methods.

## C# conventions

- `Directory.Build.props`: `Nullable=enable`, `TreatWarningsAsErrors=true`, `ImplicitUsings=enable`,
  analyzers on. File-scoped namespaces. One public type per file.
- Async all the way; every async method takes and passes a `CancellationToken`. Never `.Result`/`.Wait()`.
- DTOs and value objects are `record`s. Entities are classes with **private setters**; state
  changes only through methods that enforce invariants (e.g. `ticket.Redeem(now)`, `order.Confirm()`).
- Expected business failures return `Result<T>` with an error code (e.g. `InventoryErrors.Insufficient`).
  Exceptions are only for bugs and infrastructure failures.
- Never call `DateTime.Now/UtcNow` or `DateTimeOffset.UtcNow`. Inject `TimeProvider`.
- IDs: `RoutedId.CreateBeside(parentId)` for anything belonging to an event, so it lands on the event's
  shard; `Entity.NewId()` (UUID v7) otherwise (ADR 0017). Times: `DateTimeOffset` in UTC. Venue time zone = IANA string,
  converted only for display, sales windows and report ranges.
- Money: the `Money` value object (`decimal` + ISO 4217 currency). Never `double`/`float` for money.
- Options pattern with `ValidateDataAnnotations().ValidateOnStart()` for all config.
- Secrets: `dotnet user-secrets` locally, environment variables in CI/prod. Never in
  `appsettings*.json`, never committed. `.env` is gitignored.

## API conventions (design doc §4)

- Routes: `/api/v{version}/...`, plural kebab-case resources. Controllers are thin:
  map request → call one application service method → map result.
- JSON: camelCase, ISO 8601 UTC, money as `{ "amount": "25.00", "currency": "USD" }` (string amount).
- Errors: RFC 9457 problem details with `code` and `traceId`. One central mapper from
  `Result` error codes to HTTP status; controllers never build error bodies by hand.
- Status codes: 201 create, 202 async, 400 unparseable, 401/403 auth, 404 (also for other
  tenants'/partners' data), 409 state conflict, 412 stale ETag, 428 missing If-Match,
  422 validation, 429 rate limit. Never 200 with an error body.
- `Idempotency-Key` required on POST for carts, checkout, refunds, voids, exchanges.
- `ETag`/`If-Match` (from `RowVersion`) on all admin updates.
- Cursor pagination (`limit`, `cursor`, `nextCursor`); max limit 200; no offset paging.
- Every endpoint declares which database it works on with `[DataOn]` (ADR 0017).
- Every endpoint has XML doc comments, response types (`[ProducesResponseType]`) and examples
  so the OpenAPI doc is complete.
- Additive changes only within a version. Breaking changes need a new version and an ADR.

## Non-negotiable invariants

Breaking any of these is a critical bug. Each must have a test that proves it.

1. **Inventory changes only through `InventoryRepository`'s atomic conditional SQL**
   (`UPDATE ... WHERE Capacity - Held - Sold >= @Qty`). Never read-check-write in C#.
   The `CK_Inventory_Bounds` check constraint must exist.
2. **Redemption is one atomic UPDATE.** Two concurrent scans of one ticket → exactly one `Accepted`.
3. **Order, Hold, Ticket and Payment state machines** allow only the transitions in the spec.
   Hold transitions guard with `WHERE Status = 'Active'`.
4. **Prices are frozen** on `OrderLine` at checkout; refunds use the frozen breakdown.
5. **Outbox messages are written in the same transaction** as the change they describe.
   Nothing publishes to RabbitMQ or calls a webhook inside a request.
6. **No card data** is ever received, logged or stored. Only provider references.
7. **Tenant and channel scoping**: EF global query filters on `OrganizationId` (and `ChannelId`
   for partner tokens). `channel_id` comes from the token, never the request body.
8. **Orders, tickets, payments and refunds are never hard-deleted.** State changes + audit rows.
9. Sensitive actions (refund, void, capacity change, role change) write an `AuditEntry`.

## Testing rules

- Write the test with the feature, in the same commit. Test-first for domain rules and invariants.
- Unit tests: domain entities, value objects, pricing engine, validators. No I/O, no mocks of
  your own domain.
- Integration tests: real containers via Testcontainers, one shared fixture per collection,
  database reset between tests (Respawn-style cleanup or transaction rollback).
  Never mock `DbContext` or SQL.
- Concurrency tests are required for invariants 1 and 2. Example: 1,000 parallel holds on a
  100-unit slot → exactly 100 succeed and counters reconcile.
- Auth in tests: a test JWT signing key configured only in the `Testing` environment; tests
  mint tokens with the roles/scopes they need. Never disable authorization in tests.
- Payments in tests: `FakePaymentGateway` (in-memory). Stripe is used only in manual
  test-mode runs.
- Time in tests: `FakeTimeProvider`. Never `Thread.Sleep`/`Task.Delay` to wait for expiry.
- Name tests `Method_Scenario_ExpectedResult`. Tag with `[Trait("Category", "Unit"|"Integration")]`.

## Git and CI workflow

- `main` is always green and deployable. Work on branches: `feat/m3-inventory-holds`,
  `fix/hold-expiry-race`, `chore/ci-cache`.
- Small, focused commits using Conventional Commits:
  `feat(inventory): add atomic hold placement`, `test(tickets): concurrent redemption`.
- Commit after each working, tested step, not at the end of a session.
- Never commit secrets, `.env`, `bin/`, `obj/`, or local DB files. Never rewrite pushed history.
- Never edit a migration that has been merged to `main`; add a new one.
- Push the branch and open a PR (`gh pr create`) when a feature is complete; CI must pass
  before merge.
- GitHub Actions (`.github/workflows/ci.yml`) on every push/PR, `ubuntu-latest`:
  restore (with NuGet cache) → `dotnet format --verify-no-changes` → build `-warnaserror` →
  unit tests → integration tests (Testcontainers works on GitHub runners) → upload test
  results and the generated `openapi/v1.json` as artifacts.
  From M6: OpenAPI breaking-change diff and a Docker image build.

## How to work in this repo (instructions for Claude)

1. Read `docs/progress.md` and the spec section for the task before writing code.
2. For anything larger than a small fix, write a short plan (files to touch, tests to add)
   and confirm it before implementing.
3. Implement in vertical slices: domain → application → infrastructure → controller → tests.
4. Run format, build and tests. Fix failures; never skip or delete a failing test to get green.
5. Commit with a Conventional Commit message. Update `docs/progress.md`.
6. If a design decision isn't covered by the spec, propose options, then record the decision
   as an ADR in `docs/design/adr/`.
7. Ask before: adding a package, changing a public API contract, changing the database
   schema outside the current milestone, or touching CI secrets.
8. Prefer boring, explicit code over clever abstractions. No generic repositories over EF Core.

## Milestones (exit criteria must pass before moving on)

- [x] **M1 Foundation:** solution skeleton, `global.json`, `Directory.Build.props`,
  `Directory.Packages.props`, docker compose, CI workflow, middleware pipeline, problem
  details, health checks, versioning, OpenAPI + Scalar, JWT auth, base entities, first
  migration. *Exit:* authenticated endpoint works from `/docs`; CI green.
- [x] **M2 Catalog and admin:** venues, products, bulk slots, ticket types, publish rules,
  users and roles, audit log. *Exit:* product created, configured and published via API.
- [x] **M3 Inventory and pricing:** pools, holds, expiry sweep, allotments, capacity rules,
  pricing engine, quotes. *Exit:* 1,000-parallel-holds test passes.
- [x] **M4 Orders and payments:** carts, checkout saga, idempotency store, outbox/inbox,
  Stripe adapter + fake, webhooks, reconciler. *Exit:* end-to-end purchase in Stripe test
  mode; every failure case in spec §9 has a passing test.
- [x] **M5 Tickets and after-sale:** issuance, signed barcodes, online/offline redemption,
  refunds, voids, exchanges, slot cancellation. *Exit:* buy → scan once → reject second
  scan → refund/exchange before use, all tested.
- [x] **M6 Channels and readiness:** channels, partner onboarding, rate limiting, outbound
  webhooks, reports, reconciliation, observability, k6 load tests. *Exit:* spec §14
  "Phase 1 done criteria" met.
