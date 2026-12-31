# ADR 0002: Organization provisioning is a control-plane operation, seeded in Phase 1

- **Status:** Accepted; **decision 2 superseded 2026-12-30 by
  [ADR 0030](0030-organizations-are-provisioned-by-the-platform-and-their-people-come-from-their-own-provider.md)**
- **Date:** 2026-12-16, accepted 2026-12-18
- **Milestone:** M2, prerequisite (blocks the first tenant-scoped use case)

> **Supersession note (2026-12-30).** Decision 2 — "in Phase 1, provision out of band" — has been
> superseded now that the software is to be sold to more than one organization, which is the
> trigger this ADR itself named under *Consequences / Bad*. Onboarding moves to a privileged
> command that provisions both halves and verifies they match. **Decisions 1, 3 and 4 stand**, and
> decision 1 — no tenant-creating endpoint under tenant authentication, in any version — is
> reinforced rather than relaxed. `--seed` is not removed: it remains the mechanism for
> development and for the integration suite's organization.

> **Acceptance note (2026-12-18).** Accepted and implemented as the first step of M2. Three
> points were open at proposal time and are settled as follows.
>
> **The seeder mechanism is the `--seed` switch,** not a separate deploy-pipeline step. With
> `--seed` the process provisions and exits without binding a port, so a pipeline can still run
> it as its own task; the switch is the mechanism and the pipeline step is just one caller. This
> keeps one code path exercised by both local use and deployment.
>
> **The organization identity is configuration, not a compiled-in constant.** `SeedOptions`
> binds `Seed:OrganizationId` and `Seed:OrganizationName`, validated with
> `ValidateDataAnnotations().ValidateOnStart()`. The ADR's "single documented constant" would
> have pinned every environment to the development realm's value; the claim differs per realm,
> and a mismatch is silent, so it belongs in configuration where each environment sets it.
>
> **Decision 3 (`IPlatformScope`) is deferred to M4,** where the outbox dispatcher first needs
> it. Seeding turned out not to require a filter escape at all: `PlatformTenantContext` narrows
> the context to the organization being provisioned, so the filter *matches* that row rather
> than hiding it. That is strictly safer than a bypass — a bug under-reads instead of leaking
> across tenants — and it means the escape hatch can be designed when there is a real
> cross-tenant reader to design it against, rather than speculatively now.

## Context

Every use case from M2 onward is created *by* an authenticated user *inside* an organization.
`ITenantContext.OrganizationId` comes from the token's `org_id` claim, and
`TicketingDbContext` applies a global query filter on that value to every entity
(CLAUDE.md invariant 7). Creating an organization cannot work that way, for three reasons.

**There is no tenant to act within.** A caller cannot be `OrgAdmin` of an organization that
does not exist, so there is no `org_id` claim to scope by. The operation sits *above*
tenancy rather than inside it.

**The filter hides the table from itself.** `TicketingDbContext` line 67 filters
`Organization` by `o => o.Id == CurrentOrganizationId`, and `ITenantContext` specifies that an
absent tenant yields `Guid.Empty`, which "must match no rows rather than every row". A
platform-level query such as "list all organizations" therefore returns nothing, correctly and
silently.

**It is a two-system operation.** A row in SQL Server is only half of an organization. The
`org_id` claim has to exist in Keycloak as a user attribute, mapped into the token by the
protocol mapper at `docker/keycloak/ticketing-realm.json` line 85. Neither system alone
constitutes an organization existing, and nothing currently keeps them consistent.

The immediate, concrete consequence: the realm pins `org_id` to
`0194a1b2-c3d4-7000-8000-000000000001` for both development users, and no `Organizations` row
with that ID exists. Until one does, the first tenant-scoped query written in M2 will return
zero rows with no error and no log line.

Phase 1 is explicitly single-tenant — `Organization.cs` line 16: *"Phase 1 runs a single
organization, but every table carries `OrganizationId` so multi-tenancy later needs no
migration."* So the question is not how to onboard clients at volume; it is how to get one
organization to exist without inventing a control plane we do not yet need.

A related case exists already and shares the same shape: the **outbox dispatcher** in
`Ticketing.Worker` must read `OutboxMessage` rows across all tenants, but
`TicketingDbContext` line 70 filters them by organization. Background work that legitimately
runs outside a tenant is the same problem as provisioning, and both need one sanctioned way to
step outside the filter rather than ad-hoc `IgnoreQueryFilters()` calls at the call sites.

## Decision

**1. Organization provisioning is never exposed under tenant authentication.** There will be
no `POST /api/v{version}/organizations` reachable with an `org_id` token, in any version. The
resource is control plane, not data plane, and conflating them would mean a tenant-scoped
token could create a tenant.

**2. In Phase 1, provision out of band.** A seeder, invoked explicitly and idempotently, is
the whole mechanism:

- A `DbSeeder` in `Ticketing.Infrastructure`, run by an opt-in command-line switch on the API
  (`--seed`) or a dedicated step in the deploy pipeline. Not on startup — see ADR follow-up
  below on migrations and horizontal scale.
- It creates the single organization with the ID the realm already pins, via
  `Organization.Create`, so the entity's own rules still apply. Seeding writes no row the
  domain would reject.
- The identity half stays declarative: `ticketing-realm.json` is imported by
  `docker compose`, and the two IDs are kept in step by a single documented constant rather
  than by code.
- It is safe to run repeatedly, and it writes an `AuditEntry` recording that the organization
  was provisioned, so the audit trail has no unexplained origin.

**3. Add one sanctioned escape from the query filter**, used by the seeder and the outbox
dispatcher, rather than scattering `IgnoreQueryFilters()`. A narrow, explicitly named
abstraction in `Ticketing.Application` — for example `IPlatformScope` — whose implementation
is the only place filters are bypassed, so every cross-tenant read is greppable in one spot
and reviewable as a set. Controllers never have access to it.

**4. Record the shape of the eventual platform API without building it.** When onboarding
becomes routine, this becomes a separate surface: a distinct route prefix, a platform-admin
role that is *not* a realm role in the tenant realm, provisioning of Keycloak state through
its Admin API in the same operation, and its own audit trail. That is a milestone of its own
and should get its own ADR, superseding this one's decision 2.

## Consequences

**Good**

- M2 starts with a working tenant instead of a silent empty-result bug.
- The control-plane boundary is settled before any endpoint exists, which is the only cheap
  time to settle it. Adding tenant provisioning to the tenant API later and then removing it
  would be a breaking change under CLAUDE.md's versioning rules.
- Cross-tenant data access becomes an enumerable list rather than a pattern anyone can reach
  for, which is what makes invariant 7 auditable.
- The outbox dispatcher's cross-tenant read gets a sanctioned mechanism in M1's own idiom,
  before M4 depends on it.

**Bad**

- Onboarding a second organization in Phase 1 is a manual, two-system operation: a seeder
  change and a Keycloak user attribute. Acceptable while the count is one; not acceptable past
  a handful, which is the trigger to build the platform API.
- The SQL organization ID and the realm's `org_id` attribute are coupled by convention. A
  mismatch produces empty results rather than an error. Mitigated by asserting the pairing in
  an integration test, so the failure is loud at build time instead of silent at runtime.
- `IPlatformScope` is, by construction, a way to defeat the tenancy invariant. It has to stay
  small and stay reviewed.

**Follow-up**

- An integration test must assert that the seeded organization ID matches the `org_id` the
  development realm issues, so the two cannot drift unnoticed.
- Migrations and seeding both need to run as discrete deploy steps, not on application
  startup. With the horizontally scaled deployment this service targets, N pods racing to
  apply the same migration is a live failure mode. Worth its own ADR when deployment is
  designed in M6.

## Alternatives considered

- **Seed inside an EF Core migration** (`HasData` or raw SQL in `Up`). Rejected: it bypasses
  `Organization.Create`, so the row exists without the domain's rules ever running, and
  CLAUDE.md forbids editing a merged migration, which makes correcting a seeded value
  awkward. Seed data and schema have different lifecycles.
- **Seed automatically on application startup when the table is empty.** Rejected: it races
  across pods, it runs in production by accident, and "the table is empty" is a dangerous
  trigger for a write.
- **Expose `POST /api/v1/organizations` guarded by a platform-admin realm role.** Rejected for
  Phase 1: it puts a control-plane resource on the tenant surface, where the query filter must
  then be bypassed inside a normal controller, and it means a compromised token-issuing path
  can create tenants. Deferred to the separate platform API instead.
- **Make `Guid.Empty` match all rows**, so unauthenticated contexts see everything and the
  seeder needs no escape hatch. Rejected outright: it inverts the fail-safe direction of
  invariant 7, and any bug that loses the tenant claim becomes a cross-tenant data leak rather
  than an empty result.
