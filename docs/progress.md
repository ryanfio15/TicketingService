# Progress

Current state of Phase 1. Updated at the end of every work session (CLAUDE.md).
Spec: `docs/design/phase1.md`.

## Current milestone

**M2 Catalog and admin** — complete 2026-12-19. Exit criterion met.

*Exit criterion:* a product created, configured and published via the API.

396 tests green (201 unit, 195 integration), `dotnet build -warnaserror` clean,
`dotnet format` clean.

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

### Carried into M3

Deferred deliberately, each with the milestone that picks it up:

- **Inventory pools per slot.** Slots carry no capacity of their own; `InventoryPool` takes it
  from the product's default at M3, which keeps capacity in one place and invariant 1 intact.
- **Bulk slot generation as a worker job** (spec §12.4). Synchronous and capped at 2,000 slots
  per request until the worker exists in M4.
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
| M3 Inventory and pricing | Next |
| M4 Orders and payments | Not started |
| M5 Tickets and after-sale | Not started |
| M6 Channels and readiness | Not started |

## Decisions made

Recorded here when small; as an ADR in `docs/design/adr/` when they shape the architecture.

| Date | Decision | Rationale |
| --- | --- | --- |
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
- **What happens when the tax service is down at checkout** — refuse the sale, fall back to
  configured rates, or fall back and mark the order for review. Needed before checkout is built
  in M4, not before M3. Whichever is chosen, the order must record which source produced its tax
  lines, or a fallback-priced order cannot be found again.
