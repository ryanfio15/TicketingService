# 0007. Tests may substitute dependencies, never host configuration

- Status: accepted
- Date: 2026-12-21
- Deciders: maintainer

## Context

On 2026-12-21, running M4's Stripe demo by hand found three defects in code that 574 automated
tests declared correct. They were unrelated in mechanism and identical in cause.

| Defect | Harness said | Host actually does |
| --- | --- | --- |
| Every role-protected endpoint 403'd a real token | tokens carry `ClaimTypes.Role` | Keycloak emits `roles` |
| Reconciler expired a **paid** order | `TenantOverride` supplies a tenant | worker is `NoTenantContext`, `Guid.Empty` |
| Webhook would refund **every** successful payment | callbacks carry a bearer token with `org_id` | Stripe sends no token; the endpoint is anonymous |

In each case the suite was not wrong about the code. It was correct about a configuration that no
deployment uses. The tests asked "does authorization work when roles arrive as `ClaimTypes.Role`"
and truthfully answered yes — a question nobody needed answered.

The third is the clearest. `PurchaseFlowTests.PostWebhookAsync` reused the authenticated client
from `CreateClient()`, so the provider's callback arrived with `Authorization: Bearer …` carrying
`org_id`. The tenant resolved, the hold statements matched, the order confirmed, the test passed.
In production the webhook is necessarily anonymous — it authenticates by signature — so the tenant
was always empty, hold conversion always failed, and the system would have refunded every paid
order as `RefundedUnavailable` while the seats sat there held for that very order. **The happy
path of a milestone marked code-complete had never once been exercised as it actually runs.**

Note what did *not* cause a single one of these: `FakeTimeProvider`, `FakePaymentGateway`, or
Testcontainers standing in for SQL Server, Redis and RabbitMQ. Those substitutions have been in
place since M1 and have never hidden a defect, because each answers the same contract its real
counterpart does. A fake clock is still a clock.

## Decision

A test may replace a **dependency behind a port**. A test may not replace a **value the host
supplies as configuration**.

Dependencies — substitution allowed, and encouraged:

- `TimeProvider` → `FakeTimeProvider`
- `IPaymentGateway` → `FakePaymentGateway`
- `ITaxCalculator`, and any other port with a fake
- Real infrastructure through Testcontainers

Host configuration — must match production, and a test that needs it different is testing the
wrong thing:

- claim names and claim types (`RoleClaimType`, `NameClaimType`, audience, issuer)
- the tenant: a path with no request has no tenant, so the test must run it with none
- authentication state: an anonymous endpoint must be exercised anonymously
- connection strings, provider selection, and anything else read from `IConfiguration` at startup
- the wire contract, including JSON serialiser options (see ADR 0006)

The practical test, when writing or reviewing: **if this value were wrong in production, would
this test still pass?** If yes, the test is asserting about the harness, not the system.

`TicketingApiFactory.TenantOverride` remains, because a test that resolves application services
outside a request genuinely has no other way to get a tenant — the inventory concurrency tests
exist to exercise SQL, not the web layer. But any test of a **worker or webhook entry point** must
leave it empty, because that is what those hosts do.

## Consequences

Each of the three defects now has a test that runs the production configuration and fails if the
fix is reverted:

- `AuthenticationTests.RoleProtectedEndpoint_WithLegacyRoleClaimTypeToken_Returns403` — pins the
  claim name from the other side, so restoring `ClaimTypes.Role` fails the build.
- `OrderReconcilerTests.Reconcile_WithNoTenantAsInTheWorker_StillFindsThePaymentAndConfirms` —
  clears the tenant to `Guid.Empty`, as `NoTenantContext` leaves it, and asserts both
  `Confirmed == 1` and `Expired == 0`.
- `PurchaseFlowTests.PostWebhookAsync` — builds its own anonymous client and ignores the caller's.
- `HoldLifecycleTests.Release_ForAnotherTenantsHold_DoesNothing` — passes a stranger's
  organization id explicitly instead of mutating ambient state, so it tests the SQL guard rather
  than the plumbing.

Two design changes follow from the rule rather than from the individual bugs:

- `ConvertHoldAsync` and `ReleaseHoldAsync` take the organization as an argument. Reading it from
  ambient context meant two of three callers supplied a value they did not have. Explicit
  parameters cannot be absent.
- `TicketingJson` is the single definition of the wire shape, shared by the API and the suite, so
  the tests cannot hold their own view of the contract.

This rule is not mechanically enforced. Enforcing it — for example by failing any test that sets
`TenantOverride` while touching a worker entry point — was considered and deferred: the check is
easy to evade and hard to scope, and the cases are rare enough to catch in review now that the
pattern is named. Revisit if a fourth instance appears.

**M5 is where this matters next.** Redemption runs on the same inventory statements, and an
offline or gate-device scan is exactly the kind of caller that arrives without the ambient context
a request would carry.
