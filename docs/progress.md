# Progress

Current state of Phase 1. Updated at the end of every work session (CLAUDE.md).
Spec: `docs/design/phase1.md`.

## Current milestone

**M1 Foundation** — complete 2026-12-15. Both exit criteria met. Awaiting review on PR #1.

*Exit criteria:* an authenticated endpoint works from `/docs`, and CI is green.

### Done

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

- [x] An authenticated endpoint works: `GET /api/v1/whoami`, verified against the live stack
      with real Keycloak tokens and by 8 automated tests.
- [x] CI is green: run 49664107999 passed in 1m31s, uploading the TRX results and the
      OpenAPI document as artifacts.

Remaining: review and merge PR #1, then start M2. M2's first tenant-scoped use case is
blocked on [ADR 0002](design/adr/0002-organization-provisioning.md), below.

Known cosmetic issue: the runners annotate every run because `actions/upload-artifact@v5`
still targets Node.js 20. There is no newer version; it clears when upstream ships one.

## Milestones

| Milestone | Status |
| --- | --- |
| M1 Foundation | Complete, in review (PR #1) |
| M2 Catalog and admin | Next. Blocked on ADR 0002 (organization provisioning). |
| M3 Inventory and pricing | Not started |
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

## Proposed: organization provisioning is a control-plane operation

**Status: proposed 2026-12-16. See
[ADR 0002](design/adr/0002-organization-provisioning.md).** Blocks M2's first tenant-scoped
use case. Committed on branch `docs/adr-0002-organization-provisioning` (`976852c`, pushed,
no PR opened), branched from `main` so it stays out of PR #1.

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

From spec §14, still unresolved. Neither blocks M1.

- **Hosting target** for staging and production (home server, Azure, other). Needed by M6.
- **Tax handling scope**: flat configured rates vs. a tax-service integration. Needed by M3
  (pricing stage 7).

Raised 2026-12-16, blocks M2:

- **Seeder mechanism** — ADR 0002 decision 2 proposes an opt-in `--seed` switch on the API.
  A discrete deploy-pipeline step is the alternative. Maintainer's call; the ADR stays
  *Proposed* until it is made.
