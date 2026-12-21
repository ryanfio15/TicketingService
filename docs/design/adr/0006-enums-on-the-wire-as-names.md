# 0006. Enums on the wire are names, not numbers

- Status: accepted
- Date: 2026-12-21
- Deciders: maintainer

## Context

Every enum this API exposes — `OrderStatus`, `PaymentStatus`, `CartStatus`, `ProductKind`,
`HoldStatus` — was serialised as its underlying integer, because no `JsonStringEnumConverter` was
registered and that is System.Text.Json's default. So the wire carried:

```json
{ "status": 2, "payment": { "status": 2 } }
```

This was found by hand during the M4 Stripe demo, not by a test. No automated test could have
found it: every test posts and reads typed objects, so both ends agree on the numbering whatever
it is. The only reader who sees the difference is a human or a third-party client.

Three specific problems:

1. **`{"kind":"Event"}` is rejected with a 400.** The demo document — written against what the
   API *should* accept rather than what it does — used the name, and the request failed as
   unparseable. Anyone reading the OpenAPI document and writing the obvious client hits this.
2. **Every client keeps a copy of the numbering.** `2` means `Confirmed` only if the client's
   table agrees. Nothing on the wire says so.
3. **Inserting a member silently changes the meaning of stored data and live payloads.** Adding a
   status between `Confirmed = 2` and `PartiallyRefunded = 3` renumbers everything after it. The
   enums are explicitly numbered, which protects the database, but a client that hard-coded `3`
   is now wrong with no error anywhere.

Problem 3 is the one that decides it. The numbering is an internal storage detail; publishing it
as the contract couples every partner to a choice we need to stay free to change.

## Decision

Serialise enums as their member names, by registering `JsonStringEnumConverter` once in
`TicketingJson`, which the API's MVC options and the integration suite both read.

```json
{ "status": "Confirmed", "payment": { "status": "Succeeded" } }
```

Input accepts **both** names and numbers, which is `JsonStringEnumConverter`'s default behaviour.
A client written against the numeric shape keeps working.

## Consequences

**This is a breaking change to responses**, and CLAUDE.md requires a new version for those. It is
being made inside v1 anyway, deliberately, because:

- No partner has integrated. Channels and partner onboarding are M6; the only consumers today are
  this repository's own tests and the demo document.
- The alternative — carrying numeric enums through to M6 and introducing v2 to fix them — means
  publishing a contract we already know is wrong, then asking the first partners to migrate off
  it.
- Waiting makes it strictly more expensive and never makes it cheaper.

If any external client existed, the answer would be the other one: v2, with v1 frozen. The window
for this change closes when the first partner token is issued.

Other consequences:

- The OpenAPI document now lists the names, so generated clients get real enum types.
- Tests deserialise through `ReadTicketingJsonAsync`, which supplies the API's own options. A test
  reading with framework defaults would fail against a correct response, so this is not optional
  plumbing — see ADR 0007 on why the suite must not hold its own view of the contract.
- `ProductKind` is still accepted as `1` *and* `"Event"`, so the demo document's existing numeric
  payload keeps working while the readable form becomes the documented one.

## Alternatives considered

**Leave it.** Rejected: it exports the storage numbering as the public contract, and the cost of
changing rises with every integration.

**Annotate each enum with `[JsonConverter]`.** Would work for both ends with no options plumbing,
because the attribute travels with the type into tests. Rejected: the enums live in
`Ticketing.Domain`, which CLAUDE.md keeps free of infrastructure concerns, and how a value is
rendered on an HTTP response is not a domain rule.

**Separate wire enums in the DTO layer, mapped by hand.** Correct layering and full freedom to
diverge, but doubles every enum and adds a mapping to forget. Reconsider only if a wire name ever
needs to differ from a domain member name.
