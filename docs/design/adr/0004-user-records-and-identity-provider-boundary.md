# ADR 0004: User records and the identity provider boundary

- **Status:** Accepted
- **Date:** 2026-12-19
- **Amended:** 2026-12-19 — decision 1 re-worded, decision 3 superseded, limitation 7 added
- **Milestone:** M2
- **Spec:** `docs/design/phase1.md` sections 5 and 12.6

## Context

Spec section 12.6 specifies user and role management as:

- Identities live in the OIDC provider. The API keeps an `AppUser` record per person: provider
  subject ID, organization, roles, venue assignments and status.
- `POST /users` invites a user through the provider.
- `PUT /users/{id}/roles` changes roles (OrgAdmin only). The last OrgAdmin cannot be removed.
- `POST /users/{id}/disable` revokes sessions at the provider. The API also caches user status
  for at most 60 seconds, so a disabled user is locked out within a minute even if their token
  has not expired.

Two of these reach outside the API. Inviting a user and revoking their sessions are calls to
Keycloak's Admin API, which needs admin client credentials, a realm management role, and
failure handling for an external dependency. Caching user status needs Redis, whose adapter
arrives with the rest of the caching layer.

M2's exit criterion is "product created, configured and published via API". Nothing in it
requires provider integration, but the authorization model does need to exist, because roles
decide who may do everything else in the milestone.

## Decision

### 1. The provider asserts identity and roles; the API records provisioning and withdrawal

An earlier draft of this ADR was headed "the API owns authorization; the provider owns
authentication". That overstated what the code does and what was intended, so it is re-worded
here rather than left to mislead.

What is actually true:

- The provider is the only source of **who the person is**, and also of **which roles they
  hold**. Authorization policies read the token's role claims (`AuthenticationExtensions`), and
  that is deliberate: Keycloak's realm roles stay the grant.
- `AppUser` is the organization's own record of the person: that they were provisioned here, who
  they are for the audit trail, which roles they were approved for, and — decisively — whether
  their access has been **withdrawn**.
- The API never stores credentials, never stores a password hash, and never becomes a second
  place a person's identity can be created.

The record is therefore a **deny list, not an allow list**. A token whose subject has no local
record still authorizes on its claims; the record is consulted to take access away. The three
states of `UserAccessStatus` — `NoRecord`, `Active`, `Disabled` — exist so that "this
organization has never heard of them" can never be collapsed into "this organization says they
are fine".

### 2. `POST /users` links an existing provider subject rather than claiming to send an invite

The request carries the OIDC `sub` of someone who already exists in the provider, not an email
address to invite.

This is deliberately narrower than the spec's wording, and the narrowing is visible in the API
rather than hidden. The alternative considered and rejected was to keep the `POST /users`
invite shape and back it with a no-op provider adapter for M2. That would answer `201` to an
invite request without an invitation having been sent, so an operator would believe a person had
been contacted when nothing had happened. A stub that silently succeeds on an outward-facing
action is worse than an endpoint that does less and says so.

When the Keycloak adapter lands, `POST /users` gains an invite-by-email shape alongside the
link-by-subject one. That is an additive change within the version, which the API conventions
allow.

### 3. Disabling is enforced on the very next request

`POST /users/{id}/disable` sets the record's status, and `UserStatusMiddleware` — sitting
immediately after authentication — refuses any subsequent request from that subject with a 403
carrying `APP_USER_DISABLED`. Their existing access token stays cryptographically valid, because
the API cannot un-issue it; the organization's record of the withdrawal is what refuses the call.

**This supersedes the original decision**, which deferred the status check to M4 on the grounds
that it needed the spec's 60-second cache and therefore Redis. That premise was wrong. The cache
is an *optimisation* of a check that is a single indexed seek on the unique
`(OrganizationId, Subject)` index this milestone already created. Reading SQL per request is
strictly **stricter** than the spec's wording: locked out on the next request rather than within
a minute.

The original deferral would also have shipped the exact defect decision 2 refuses — an
outward-facing action reporting success while changing nothing an attacker would notice. An
endpoint that answers `200 OK` to "revoke this person's access" without revoking anything is the
same category of problem as a `201` for an invitation nobody sent.

Three points on the shape of the check:

- **Machine tokens are exempt.** A client-credentials token has no `sub`; it identifies an
  application, with no user record to withdraw. Those authorize on scopes alone.
- **Anonymous endpoints are exempt.** The check keys off endpoint authorization metadata, so a
  health probe does not start failing because a withdrawn token was attached to it.
- **Withdrawal is per organization.** The tenant query filter scopes the lookup, so one
  organization disabling a person does not disable them in another where they also hold roles.

What remains deferred to M4 is session revocation at the provider: a disabled person can still
obtain a *fresh* token from Keycloak, which this API will also refuse, but which leaves them
appearing to sign in successfully. The 60-second Redis cache is deferred as a performance
measure only, to be added if the per-request read shows up in profiling — not as a correctness
fix.

### 4. `IIdentityProvider` is not introduced yet

A port with no implementation and no caller is harder to design correctly than one written
against a real adapter. The operations that need it, invite and revoke, are not in M2, so the
port is introduced in the milestone that implements them, shaped by what Keycloak's Admin API
actually requires.

### 5. Roles live in their own table

Roles are a child table rather than a delimited column, because the "last OrgAdmin cannot be
removed" rule needs a reliable count of administrators. Counting with a `LIKE` over a delimited
string is the kind of thing that works until a role name becomes a substring of another.

### 6. Venue assignments are deferred to M5

The spec lists venue assignments on `AppUser`. They exist to scope gate staff to the venues they
may scan at, which is enforced at redemption in M5. Adding the field in M2 would mean shipping a
column nothing reads or enforces. It arrives with the enforcement.

### 7. Known limitation: role assignments can drift from the provider

This follows directly from decision 1 and is recorded rather than solved.

Because policies read the token's role claims, `PUT /users/{id}/roles` changes what the
organization has *approved* but not what the person can *do* — that follows Keycloak's realm
roles. The two can disagree in both directions: a role granted here and not in Keycloak grants
nothing, and a role granted in Keycloak and not here is exercised without ever having been
recorded or audited by this API.

This is the assignment-level counterpart to a problem already solved at the name level.
`RoleNameConsistencyTests` fails the build if the domain's role *names* and the API's policy
constants drift, because a name mismatch silently grants nothing or silently locks everyone out.
Nothing detects a mismatch in *assignments*, and no test can: the authoritative set lives in
another system, so detecting drift requires reading Keycloak at runtime, which is the M4 adapter.

The intended resolution, for M4 when that adapter exists: `PUT /users/{id}/roles` writes through
to the provider in the same operation, making the API's record a projection of the grant rather
than a parallel claim about it, and a reconciler reports any pair that has diverged. Until then
the limitation is that an operator can change roles here and see no effect, which the endpoint's
own documentation should not pretend otherwise about.

The `LastAdministrator` rule is the one place this matters today: it counts administrators from
the API's records, so it protects against *this API* removing the last one. It cannot protect
against someone stripping the OrgAdmin realm role directly in Keycloak.

## Consequences

**Good.** The authorization model, the last-administrator rule and the audit trail for role
changes are real and tested in M2. Disabling a user takes effect on their next request, proven by
a test that replays an unchanged token across the change. No outward-facing action reports
success it did not perform. Keycloak stays the only identity store.

**Bad.** `POST /users` has a narrower shape in M2 than the spec's final wording, and gains the
invite form later. Every authorized request now costs one indexed read, which means an
authenticated request touches SQL even on endpoints that otherwise would not — the integration
tests for authentication needed a database as a result. Role assignments can drift from the
provider, per limitation 7.

**Open items for M4:** the Keycloak Admin adapter behind `IIdentityProvider` (invite, revoke
sessions); write-through and reconciliation for role assignments (limitation 7); the 60-second
status cache in Redis, as a performance measure rather than a correctness one.
**Open for M5:** venue assignments.
