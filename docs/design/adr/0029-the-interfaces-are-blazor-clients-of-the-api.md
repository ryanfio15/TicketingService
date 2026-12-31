# 0029. The organization and shopper interfaces are Blazor clients of the API

- Status: accepted
- Date: 2026-12-30
- Amended: 2026-12-30 — decision 2 re-worded; `Ticketing.Contracts` may reference `Ticketing.Domain`
- Deciders: maintainer

> **Amendment (2026-12-30).** Decision 2 originally forbade `Ticketing.Contracts` from referencing
> `Ticketing.Domain` as well as `Ticketing.Application`. Building the second slice showed that
> rule forbids sharing any real contract: `ProductResponse` is typed on `ProductKind`,
> `PartnerResponse` on `ChannelType` and `PartnerStatus`, and so on. Those enums are the wire
> vocabulary by [ADR 0006](0006-enums-on-the-wire-as-names.md)'s decision, and they are domain
> types. So the reference to `Domain` is **allowed**, and the reference to `Application` — the use
> cases, and the validation package they bring — is still forbidden. Two things keep the
> allowance narrow: a contract type carries no behaviour that belongs to the server, and
> WebAssembly publishing trims what nothing references, so a browser receives the enums a screen
> actually uses rather than the entities. The original wording is left below so the reasoning
> that produced it is still legible.

## Context

`docs/design/phase1.md` section 2 lists as a non-goal: *"Any end-user UI beyond Swagger UI and a
minimal admin test client."* The maintainer has now asked for two real interfaces — one for an
organization's own staff, one for shoppers — so that non-goal is lifted. Nothing else in the
spec changes; section 544 already anticipated this exactly: *"Phase 1 has no separate admin
backend, so any future admin UI is just another client."*

Two facts about the existing system shaped the decision.

**The realm already expects them.** `docker/keycloak/ticketing-realm.json` declares
`ticketing-web` as *"First-party web store and staff login"*: a public client, standard flow,
`pkce.code.challenge.method` of `S256`, redirecting to `localhost:5000` and `5001`. Signing an
interface in needs no realm change.

**Nothing could have called the API from a browser.** There was no CORS configuration anywhere
in `Ticketing.Api`, so every cross-origin call would have been refused by the browser before it
reached a single line of this system's code.

A third question was asked at the same time and is answered here because the answer is the same
boundary: **should an operator create organizations and link partners through a command line or
through an interface?**

## Decision

**1. Both interfaces are Blazor, and both are clients.** `Ticketing.Admin` is a WebAssembly
application; the shopper storefront will be a Blazor Web App with static server rendering, for a
reason that is commercial rather than architectural — a ticket buyer arrives at an on-sale on a
phone, and a WebAssembly download before the first paint loses sales that a server-rendered page
keeps. Neither project holds a connection string, reaches a database, or enforces a rule. Every
check an interface appears to make is made again by the API, because a WebAssembly assembly is
downloaded to the visitor's machine, where its role claims can be read and edited.

Blazor rather than a JavaScript framework: it shares this solution's language, analyzers,
`dotnet format`, warnings-as-errors and CI job, and it can reference the contract records
directly instead of generating a client from the OpenAPI document and keeping the generator
honest. The cost is accepted and stated under consequences.

**2. There is one contract project, `Ticketing.Contracts`, referenced by both sides.** The
records the HTTP surface exchanges live there, with no package references and no reference to
`Ticketing.Application` or `Ticketing.Domain`: a contract that drags the use cases or the
entities into a browser download is not a contract. `TicketingJson` moved there too, because its
own summary already claimed to be *"the single definition of this API's JSON shape, so the
server and anything that deserialises its responses cannot disagree"* — which was true of the
tests and is now true of the interfaces (ADR 0006).

**3. Cross-origin access is configured, never permissive.** One policy, named origins only. There
is deliberately no `AllowAnyOrigin` branch, not even for Development: an allowed origin may read
authenticated responses, and the distance between a permissive development setting and the same
setting in production is one forgotten environment check. Credentials are not allowed, because
nothing here authenticates with a cookie. A value that is not an absolute origin — a wildcard, a
path, a trailing slash — fails validation at startup, because `WithOrigins` accepts all of them
happily and then matches nothing, which presents as an interface that signs in and can do
nothing, with no server-side trace.

`UseCors` sits before authentication and before the rate limiter. A preflight `OPTIONS` carries
no `Authorization` header by specification, so authenticating it refuses it and the browser never
sends the real request; and a preflight must not spend a permit, which would halve every browser
client's effective limit.

**4. Creating an organization stays a privileged command; linking a partner is an interface.**
These sit on opposite sides of the control-plane boundary [ADR 0002](0002-organization-provisioning.md)
drew, and the boundary decides the answer, not which is pleasanter to build.

- Creating an organization is **control plane**. ADR 0002 decision 1 forbids
  `POST /api/v{version}/organizations` under tenant authentication *in any version*, so there is
  no HTTP surface for an interface to call. It is also a two-system operation — a row in SQL
  Server and an `org_id` attribute in Keycloak — where a mismatch yields empty results rather than
  an error. It is done by staff, a handful of times, and a wrong value fails silently. That is the
  shape [ADR 0028](0028-shards-are-controlled-by-a-person.md) answered with a privileged command
  line, for the same reasons, including that it needs Keycloak administrator credentials the
  tenant API must not hold.
- Linking a partner is **data plane**, and `PartnersController` already implements all of it,
  `OrgAdmin` only. The person doing it is a customer's own administrator performing a routine
  business task, who should hold a token and never a shell. It belongs in `Ticketing.Admin`.

The rule, for the next case: **who does it, how often, and do they have shell access.**

## Consequences

- **The published contract loses its only two schema descriptions, and a wider gap is now
  visible.** Moving `WhoAmIResponse` out of `Ticketing.Api` dropped its property descriptions
  from `openapi/v1.json`, which is committed and diffed by CI. The cause is worth recording
  because it is not obvious: `Microsoft.AspNetCore.OpenApi` passes a referenced project's XML
  file to its source generator, and the generated cache *does* contain the comments, but they do
  not reach the schema descriptions of a type declared outside the compiling project. Measured
  before deciding: of 119 schemas in the document, exactly two carried any description —
  `WhoAmIResponse` and `BarcodeResponse` — because those were the only response types declared
  inside `Ticketing.Api`. Every Application-layer DTO already had none. So this change trades one
  of two for a shared contract, and leaves a real question standing: CLAUDE.md requires that
  "every endpoint has XML doc comments... so the OpenAPI doc is complete", and for schemas that
  has been quietly untrue since M2. Fixing it for all 119 is its own change.
- **Component behaviour is untested.** The repo has no component-testing package, and adding
  bUnit is a decision for the maintainer. Until then the interfaces are covered by the API tests
  beneath them and by being run; `CrossOriginTests` covers the pipeline they depend on, including
  the placement of `UseCors`, which is the part that breaks invisibly.
- **The role names now exist in a third place.** `AuthorizeView Roles="..."` in markup names roles
  that `Roles` and `AppUserRole` already define, and
  `RoleNameConsistencyTests` cannot see markup. A role renamed in the domain hides a screen rather
  than failing a build. The mitigation for now is that hiding a screen is a courtesy and the API
  refuses the call regardless; a markup-scanning test is the fix if it bites.
- **A second toolchain was avoided, and with it a codegen step, an npm lockfile, a vulnerability
  surface and a CI lane.** What was given up is the larger pool of front-end developers and the
  ecosystem of component libraries. For a storefront whose first paint matters, static server
  rendering closes most of the performance gap; for the organization interface, nothing about it
  needs the ecosystem.
- `Ticketing.Admin` has no navigation yet: its links arrive with the screens behind them, because
  a header full of links to "not found" is worse than no header.

## Alternatives considered

- **React or another JavaScript framework, with a client generated from `openapi/v1.json`.** The
  mainstream answer and the better storefront ceiling. Rejected for the toolchain cost in a repo
  that is otherwise pure .NET and PowerShell, and because the generated client is a second
  definition of the contract that has to be kept regenerated.
- **Razor Pages inside `Ticketing.Api`.** Cheapest of all, and rejected on spec section 544: it
  puts the interface in the API process, so it shares its pods, its rate limits and its blast
  radius, and the API stops being the only way in.
- **An admin interface for creating organizations.** Rejected on ADR 0002's decision 1: there is
  no endpoint to put behind it, and building one would put a control-plane resource on the tenant
  surface, where a tenant-scoped token could create tenants.
- **`AllowAnyOrigin` in Development only.** Rejected under decision 3's reasoning. The two local
  origins are named in `appsettings.Development.json` instead, which costs one line per interface.
