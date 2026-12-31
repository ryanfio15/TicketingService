# 0031. The platform plane reads every organization and writes none

- Status: accepted
- Date: 2026-12-31
- Deciders: maintainer
- Builds on: [ADR 0002](0002-organization-provisioning.md) decisions 1, 3 and 4;
  [ADR 0030](0030-organizations-are-provisioned-by-the-platform-and-their-people-come-from-their-own-provider.md)
  decision 4; [ADR 0029](0029-the-interfaces-are-blazor-clients-of-the-api.md)

## Context

[ADR 0030](0030-organizations-are-provisioned-by-the-platform-and-their-people-come-from-their-own-provider.md)
decided that a platform plane exists, that it is separate from the tenant plane in identity as well
as in routing, and that `IPlatformScope` "has to exist now" because the platform plane is the real
cross-tenant reader ADR 0002 decision 3 deferred its design against. It decided none of the detail,
and the detail is where a cross-tenant surface is either safe or quietly disastrous.

Three facts about this system shaped every decision below, and all three were checked rather than
assumed:

- **The tenant boundary is one claim and one query filter.** `HttpContextTenantContext` reads
  `org_id`, `TicketingDbContext` applies a global filter on `OrganizationId`, and an absent claim
  yields `Guid.Empty`, which matches no rows. That is invariant 7 in its entirety. Anything that
  calls `IgnoreQueryFilters` has stepped outside it.
- **About twenty places already step outside it.** The outbox dispatcher, the reconciler and the
  cross-shard order tasks all bypass the filter, because they do work that has no request behind it
  and therefore no tenant. ADR 0002 decision 3 hoped a single sanctioned reader would gather those;
  they were written before one existed.
- **Events do not live in one database.** Since [ADR 0017](0017-ids-name-their-slice-and-events-live-on-shards.md)
  a product sits on the shard that owns its slice, and since
  [ADR 0024](0024-moving-an-event-between-databases.md) it moves between them while it sells. A
  cross-tenant view that read only the control database would show a busy organization as having no
  events at all.

What makes this ADR necessary rather than obvious is that ADR 0030 *rejected* an alternative that
looks exactly like what is built here: "Put provisioning on the tenant API behind a platform-admin
role." That rejection has to be either honoured or overturned, in writing.

## Decision

### 1. The plane is reads only, and that is a property of the design rather than of this version

`GET /api/v1/platform/organizations`, its venues, its products and their slots. There is no POST,
PUT, PATCH or DELETE under the prefix, and `IPlatformScope` declares no write method, so adding one
is a deliberate act in three layers rather than a convenience somebody reaches for.

This is what honours ADR 0030's rejected alternative rather than contradicting it. What that
alternative was rejected for was *provisioning*: a token-issuing path that can create tenants, and a
query filter bypassed inside an ordinary controller to do it. Reading is a different act with a
different failure mode. A read that escapes its scope exposes data; a write that escapes its scope
destroys it, and does so outside the audit trail of the tenant whose data it changed — because
`IAuditLog` attributes entries within an organization, and a platform operator acting on a tenant
has no place in it. Provisioning therefore stays where ADR 0030 decision 1 put it: the privileged
command, which holds credentials the API must never hold.

The consequence accepted with this: a platform operator who has to *change* something for a
customer cannot do it here. They use the privileged command, or the customer's own administrator
does it. That is slower, and it is the point.

### 2. The role is not an organization role, and `OrgAdmin` is refused

`PlatformAdmin` lives in a `PlatformRoles` class of its own, deliberately not in `Roles`, because
`RoleNameConsistencyTests` requires every name in `Roles` to be an `AppUserRole` the domain
defines — and those are precisely the roles an organization's own administrator grants through the
users endpoint. A role that a tenant can grant itself is not a boundary.

`OrgAdmin` is therefore not accepted by the policy. The most privileged role inside an organization
still stops at that organization's edge, and `PlatformEndpointTests` asserts the 403: if that test
ever passes the other way, any customer's administrator can enumerate every other customer on the
deployment.

**In the development realm this is weaker than the design, and the gap is named rather than
smoothed over.** `platform@ticketing.local` holds the role beside the organization roles in the one
realm `docker/keycloak/ticketing-realm.json` declares. ADR 0030 decision 4 requires the platform
role to come from a realm the tenants do not administer, and until Keycloak Organizations is enabled
(ADR 0030 decision 2) there is only one realm to put it in. What protects the boundary today is that
nothing in the tenant API can *grant* the role; what is missing is that a realm administrator for
the tenant realm could.

### 3. `IPlatformScope` is the only cross-tenant read reachable from a request, and a test says so

The honest claim is narrower than "the only place the filter is bypassed", because that claim would
be false while the twenty worker-side bypasses exist. The claim that is both true and worth
defending is about *reachability*: a cross-tenant read **on a request path** goes through
`IPlatformScope`, behind a policy no organization can be granted.

`PlatformEndpointTests.TheApiLayer_NeverBypassesTheTenantFilter` enforces the half that can regress
silently — it fails the build if any file in `Ticketing.Api` calls `IgnoreQueryFilters` itself. A
controller is where a bypass would be reachable by an ordinary caller, so that is where a
grep-shaped test earns its keep. Gathering the worker-side bypasses behind this interface is
explicitly *not* done here; they serve code with no tenant and no request, and moving them is its
own change with its own risk.

Every predicate in `PlatformScope` names the organization explicitly. The filter is off, so the
scoping that the rest of the system gets for free has to be written out by hand, and the route
carries the organization even where the product id alone would have found the row —
`ListSlots_ForAProductOfAnotherOrganization_IsEmpty` is the test that a guessed id is not enough.

### 4. Products and slots are read from every database, and each row says which one it came from

`ListProductsAsync` fans out across `ShardScopes.All`; organizations and venues are read from the
control database, which is where they live. Two reasons, in order of importance. The first is
correctness: anything less shows an organization whose events have moved as empty. The second is
that "which database is this customer's event on?" is a question **only this plane can answer** —
the tenant API deliberately hides placement, and `Ticketing.ShardOps` answers it per database rather
than per customer. So the shard name travels on every product row, and the console shows it.

`ListSlotsAsync` stops at the first database that has the product, because a slice lives on exactly
one at a time ([ADR 0023](0023-a-database-checks-that-it-owns-an-event.md)) and the copy a move
leaves behind is deleted afterwards.

The list of organizations is **not paginated**, against the cursor-pagination rule in CLAUDE.md. A
deployment has tens of organizations, and a cursor is a contract that has to be kept additive for
ever. If that stops being true it becomes a paginated endpoint at a new version.

### 5. Reads are logged, not audited

Each read logs the actor, the organization and how many rows it saw. Invariant 9 names the actions
that require an `AuditEntry` — refund, void, capacity change, role change — and every one of them
changes something. A row per page view would put a database write on a read path to record less
than the log already does.

This is deliberately *not* the answer for ADR 0030 decision 4's time-boxed impersonation. Acting as
an organization is a different act from listing its venues, and when it is built it is audited.

### 6. The console is a section of the organization interface, not a second application

The platform screen is a page in `Ticketing.Admin`, behind `[Authorize(Roles = "PlatformAdmin")]`,
listed last in the navigation and shown to nobody else.

ADR 0030 said the organization interface "never gains a screen that creates a tenant", and it has
not: the screen reads. What a separate console would buy is that platform code and tenant code are
not served from one origin; what it costs is a third Blazor host, a third Keycloak client, a third
deployment and a second copy of `TicketingApi`, for four read-only endpoints. The security of this
boundary is in the API and its policy, not in which bundle the markup shipped in — the interface is
a client and is trusted with no rule (ADR 0029). When the platform plane gains anything that writes,
it should be reconsidered, because by then the argument above will have changed on both sides.

## Consequences

- **The cross-tenant surface is now a reviewable set**: one interface, one implementation, one
  registration, one controller, one policy. That is the whole of it, and keeping it that way is the
  reason each of those is singular.
- **A platform operator can answer "what has this customer got, and where is it?"** without a
  database login and without impersonating anybody — which is the question that otherwise gets
  answered by someone running SQL against production.
- **Two of ADR 0030's decisions are now partly discharged and partly not.** Decision 4's distinct
  prefix, separate role and audit trail exist; its impersonation and offboarding halves do not, and
  neither does decision 1's `org` command, decision 2's federation or decision 3's SCIM. This plane
  shows tenants that something else must still create.
- **The development realm's single-realm compromise is a known weakness** until ADR 0030 decision 2
  is built (decision 2 above).
- **The platform console cannot show money.** Orders, payments and refunds read through the
  reporting database ([ADR 0021](0021-lists-and-reports-read-a-copy-of-every-shard.md)), which is
  not wired into `IPlatformScope` and is deliberately not being wired in on this change: a
  cross-tenant revenue view is a bigger decision than a catalog view, and the figures a platform
  operator actually needs are more likely billing's than a copy of each tenant's sales report.

## Alternatives considered

- **A platform-admin role that is an ordinary `Roles` entry.** Simpler by one class, and wrong:
  those are the names the users endpoint hands out, so the role would be grantable by the tenants it
  can see past.
- **Let the plane write, and audit the writes.** Rejected under decision 1. The audit trail a tenant
  can read is scoped to that tenant and attributes entries to its own people; a platform operator's
  write has no honest place in it, and inventing one is how an operator's change comes to look like
  the customer's own.
- **A separate platform console application.** Rejected under decision 6 for now, and named as the
  thing to revisit when the plane stops being read-only.
- **Read only the control database.** Half the cost, and it reports an organization whose events
  have moved as having none — the exact failure the shard work spent five pull requests making
  invisible everywhere else.
- **Put these reads on `Ticketing.ShardOps` instead of the API.** It already has cross-tenant reach
  and needs no new policy. Rejected because the audience is different: this is a question platform
  staff ask daily from a screen, and answering it by handing them a program that holds the database
  administrator's login is how that login ends up on more laptops.
