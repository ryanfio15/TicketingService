# ADR 0004: User records and the identity provider boundary

- **Status:** Accepted
- **Date:** 2026-12-19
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

### 1. The API owns authorization; the provider owns authentication

`AppUser` is the API's record of **what a person may do** inside one organization. The provider
remains the only source of **who the person is**. The API never stores credentials, never
stores a password hash, and never becomes a second place a person's identity can be created.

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

### 3. Disabling is enforced API-side now, provider-side later

`POST /users/{id}/disable` sets the record's status immediately. Per the spec's own design, the
API's cached status check is what locks a disabled user out within a minute, independent of the
provider: their existing access token stays cryptographically valid until it expires either way,
so revoking provider sessions shortens exposure but is not what stops the next request.

M2 therefore delivers the authoritative half. What is deferred is session revocation at the
provider, which shortens the window further, and the 60-second status cache, which is an
optimisation of a check that can be read straight from SQL until Redis is wired.

Two consequences follow, and both are accepted for M2 rather than glossed over:

- A disabled user's current token is still accepted until the API consults their status on each
  request. Until the authorization layer reads `AppUser` status, disabling records intent but
  does not yet block requests. The endpoint documents this.
- A user disabled here can still obtain a fresh token from the provider.

This is recorded as an open item for M4, not as done.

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

## Consequences

**Good.** The authorization model, the last-administrator rule and the audit trail for role
changes are real and tested in M2. No outward-facing action reports success it did not perform.
Keycloak stays the only identity store.

**Bad.** `POST /users` has a narrower shape in M2 than the spec's final wording, and gains the
invite form later. Disabling does not yet block an in-flight token.

**Open items for M4:** the Keycloak Admin adapter behind `IIdentityProvider` (invite, revoke
sessions); reading `AppUser` status during authorization; the 60-second status cache in Redis.
**Open for M5:** venue assignments.
