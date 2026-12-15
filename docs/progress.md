# Progress

Current state of Phase 1. Updated at the end of every work session (CLAUDE.md).
Spec: `docs/design/phase1.md`.

## Current milestone

**M1 Foundation** — in progress, started 2026-12-15.

*Exit criteria:* an authenticated endpoint works from `/docs`, and CI is green.

### Done

- [x] Repo scaffolding: `.gitignore`, `.editorconfig`, `.gitattributes`, `global.json`
      (SDK 10.0.404), `Directory.Build.props`, `Directory.Packages.props`, and a local tool
      manifest at `.config/dotnet-tools.json` with `dotnet-ef` 10.0.16.
- [x] `docs/progress.md` created (was an empty, misnamed `progress.md.md`).
- [x] Verified with a throwaway project that the props are evaluated (`net10.0`, nullable,
      warnings-as-errors, central package management) and that the `.editorconfig` rules
      actually fail a build on violation rather than sitting inert.

### Next

- [ ] Solution skeleton: 5 src projects + 3 test projects, dependency rule wired
- [ ] `docker-compose.yml`: SQL Server, Redis, RabbitMQ, Keycloak
- [ ] Middleware pipeline in the spec §2 order
- [ ] RFC 9457 problem details + central `Result` → HTTP status mapper
- [ ] Health checks: `/health/live`, `/health/ready`
- [ ] API versioning + OpenAPI + Scalar at `/docs`
- [ ] JWT bearer auth against Keycloak; one authenticated probe endpoint
- [ ] Base entities + first EF migration
- [ ] `.github/workflows/ci.yml`

## Milestones

| Milestone | Status |
| --- | --- |
| M1 Foundation | In progress |
| M2 Catalog and admin | Not started |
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

## Open questions

From spec §14, still unresolved. Neither blocks M1.

- **Hosting target** for staging and production (home server, Azure, other). Needed by M6.
- **Tax handling scope**: flat configured rates vs. a tax-service integration. Needed by M3
  (pricing stage 7).
