# 0030. Organizations are provisioned by the platform, and their people come from their own identity provider

- Status: accepted
- Date: 2026-12-30
- Deciders: maintainer
- Supersedes: [ADR 0002](0002-organization-provisioning.md) decision 2 ("in Phase 1, provision out
  of band"). ADR 0002's decisions 1, 3 and 4 stand, and decision 1 in particular is reinforced
  here, not relaxed.

## Context

[ADR 0002](0002-organization-provisioning.md) settled the control-plane boundary before any
endpoint existed, and answered Phase 1's immediate need — *one* organization — with a seeder.
It said so plainly: *"Onboarding a second organization in Phase 1 is a manual, two-system
operation: a seeder change and a Keycloak user attribute. Acceptable while the count is one; not
acceptable past a handful, which is the trigger to build the platform API."*

The maintainer now intends to sell this as enterprise software, so the count is no longer one,
and the trigger has fired. ADR 0002 decision 4 asked for the shape to be recorded before being
built; this is that record, and the parts of it that are now decided rather than sketched.

What the existing system actually provides, checked rather than assumed:

- **One Keycloak realm, with local accounts.** `docker/keycloak/ticketing-realm.json` declares
  the realm `ticketing`, two users with passwords, and `org_id` as a **user attribute** mapped
  into the token by a protocol mapper. There are no identity providers and no organizations
  configured. Keycloak is on 26.4, which supports Organizations as a first-class feature; the
  realm does not enable it.
- **`org_id` is already the only thing the API tenants on.** `HttpContextTenantContext` reads the
  claim, `TicketingDbContext` filters every entity by it, and an absent claim yields `Guid.Empty`,
  which matches no rows. Nothing about that has to change for any of this, which is why none of
  the decisions below touch the tenant API.
- **`AppUser` is a deny list, not an allow list** ([ADR 0004](0004-user-records-and-identity-provider-boundary.md)):
  *"A token whose subject has no local record still authorizes on its claims; the record is
  consulted to take access away."* That is the hinge on which automated user lifecycle turns.
- **The seeder is `--seed` on the API**, used by `kubernetes/seed.yaml`, the README's first-run
  instructions and development.

Three questions follow, and they have to be answered in this order, because each depends on the
previous one existing: how does a tenant come to exist; how do that tenant's people sign in; and
how do they stop being able to.

## Decision

### 1. A tenant is created by one privileged command, not by a seeder

`--seed` stops being the onboarding mechanism. It remains exactly what it is good for:
development, the integration suite, and the single realm-pinned organization those depend on.
Nothing about `SeedOptions` or `DbSeeder` is deleted.

Onboarding runs through a command on a privileged program — the same shape, and for the same
reasons, as [ADR 0028](0028-shards-are-controlled-by-a-person.md): the actor is platform staff, it
happens a handful of times a week at most, a wrong value fails silently, and it needs rights the
tenant API must never hold. Concretely `org add`, `org show`, `org suspend`, `org resume` and
`org remove`, where `add` performs **all** of the following or leaves nothing behind:

1. the `Organizations` row, through `Organization.Create`, so the domain's own rules run;
2. the organization in the identity provider, and its link to the customer's identity provider;
3. an invitation for the customer's first `OrgAdmin`, so no password is ever chosen by us;
4. **placement**: which database this tenant's events are created on;
5. entitlements: plan, limits, which channels are enabled;
6. an `AuditEntry` recording who asked and why, so the tenant has a provenance.

Two properties are not optional. It is **idempotent and resumable**, because it spans two systems
and will be interrupted halfway at some point. And it **verifies that the identifier in SQL Server
and the claim the provider issues are the same value**, failing loudly if they are not — ADR 0002
recorded that a mismatch "produces empty results rather than an error", and an onboarding whose
failure mode is a customer seeing empty screens a week later is the worst available outcome.

**Where it lives.** `Ticketing.ShardOps` already is the privileged staff program: it holds the
database administrator's login and the right to create and delete databases, and placement is
literally its subject. Adding `org` commands to it means one privileged program rather than two,
at the price of a name that then describes half of what it does. The recommendation is therefore
to rename it `Ticketing.Ops` with `shard …` and `org …` command groups, while nothing is
deployed from it and the cost is one rename. That is a decision about naming and may be taken
either way; what is decided here is that **there is one privileged program and it is not the API
or the worker.**

### 2. Their people come from their own identity provider, through Keycloak Organizations

An enterprise buyer's first question is whether their staff sign in with their own Entra ID or
Okta, and their second is whether leavers lose access automatically. Local accounts in a shared
realm answer neither.

**One realm, with Keycloak Organizations.** Each customer becomes an organization in the realm,
with its own federated identity provider and email-domain routing, so a person typing
`name@customer.com` is sent to the customer's provider and never sees a password field of ours.
This is enabled per realm and is not on today. `org_id` remains the claim the API tenants on, so
the API is untouched; what changes is where the value comes from and who administers the people
carrying it.

**Realm-per-tenant is the dedicated-isolation tier, not the default.** It buys separate signing
keys, password policy and branding, and costs N realms to migrate and operate, with a practical
ceiling in the hundreds. It is the right answer for the customer who demands it and the wrong
default for everyone else.

**Roles stay the provider's grant.** ADR 0004 decided that *"Keycloak's realm roles stay the
grant"*, and that holds: the customer's own groups map to this system's roles, so a role change
is something their administrator does in their directory, not a support ticket here.

### 3. Access is withdrawn automatically, through SCIM

The customer's directory is the source of truth for who works there, so it must be able to create
and deactivate people here without anyone signing in. SCIM is what their IT expects to configure,
and it fits ADR 0004's model without inventing anything: a SCIM deactivation is exactly the
withdrawal `AppUser` already records, and the 60-second status cache already bounds how long a
withdrawn person's token keeps working.

SCIM is a **new public contract** and therefore gets a versioned surface of its own and its own
ADR when it is built; it is not an addition to the tenant API's resource model.

### 4. The platform plane is separate from the tenant plane, in identity as well as in routing

ADR 0002 decision 4's requirements are adopted as written: a distinct route prefix, a
platform-admin role that is **not** a realm role in the tenant realm, provider state provisioned
in the same operation, and its own audit trail. Three consequences of building it are decided
here:

- **`IPlatformScope` has to exist now.** ADR 0002 deferred it to "a real cross-tenant reader";
  the platform plane is that reader. It stays small, it is the only place query filters are
  bypassed, and it is reviewable as a set.
- **Support access is time-boxed, consented and audited impersonation** — a token exchange into
  the tenant with a recorded reason — never a shared administrator account and never a standing
  cross-tenant role. Invariant 9 already requires an `AuditEntry` for sensitive actions, and
  reading a customer's data is the most sensitive one there is.
- **Offboarding is designed with the contract, not after it.** Export and deletion collide with
  invariant 8, which forbids hard-deleting orders, tickets, payments and refunds. The resolution
  is to erase or pseudonymise personal data while keeping the financial record, and to let the
  dedicated-database tier make "delete the tenant" a literal database drop with a retained
  backup.

## Consequences

- **Keycloak stops being a fixture and becomes a provisioned dependency.** Today it is imported
  from a JSON file and runs `start-dev` on an in-memory database. Organizations, federated
  providers and SCIM all mean realm state that is created at runtime, per customer, and must be
  backed up and restored with the same seriousness as SQL Server. The compose file's comment
  already admits `start-dev` is "fine for local work"; this is what makes a real deployment of it
  mandatory rather than advisable.
- **The isolation ladder becomes sellable, because the sharding work already built it.** Shared
  database, then a dedicated database per tenant through the machinery of
  [ADR 0027](0027-one-sql-server-per-shard-on-kubernetes.md), then a dedicated deployment. The
  same mechanism answers data residency, because a shard is placeable per region.
- **Entitlements have a home already.** `RateLimitTierMiddleware` resolves a tier per organization
  and channel, so plan enforcement extends something that exists rather than needing a new
  concept.
- **The development and test path keeps working unchanged**, because `--seed` keeps working. That
  matters more than it sounds: ADR 0007 forbids tests substituting host configuration, so the
  suite must go on provisioning its organization the way a host really does.
- **Two identities of ours now exist that can reach customer data** — the privileged program and
  the platform console — where before there was one with no cross-tenant reach at all. That is
  the real cost of this ADR, and it is why decision 4's audit requirements are not negotiable.
- The organization interface ([ADR 0029](0029-the-interfaces-are-blazor-clients-of-the-api.md))
  gains a boundary it must respect: it administers *users and partners within one tenant*, and it
  never gains a screen that creates a tenant.

## Alternatives considered

- **Self-serve signup.** Right for a product sold to small venues, wrong for one sold on contracts
  with data-residency terms and an SSO requirement. It also puts tenant creation on a
  publicly reachable path, which ADR 0002 decision 1 forbids for good reason. Worth revisiting
  only if a self-serve tier is ever sold, and then as its own plane.
- **Keep `--seed` and onboard with a runbook.** Honest about volume, and it is what happens by
  default if nothing is built. Rejected because the two-system mismatch fails silently, and a
  runbook cannot verify itself.
- **Put provisioning on the tenant API behind a platform-admin role.** Rejected again, on ADR
  0002 decision 1: it means a token-issuing path can create tenants, and the query filter must be
  bypassed inside an ordinary controller.
- **Build SCIM before SSO federation.** Rejected on ordering: SCIM provisions people into an
  organization that federation has to have established first, and a SCIM integration against local
  accounts is work that gets thrown away.
- **A second privileged program for organizations, beside `Ticketing.ShardOps`.** Rejected under
  decision 1: two programs holding administrator credentials is a larger surface than one
  program with two command groups, and placement needs both halves anyway.
