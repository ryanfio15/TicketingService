# Ticketing Service API — Phase 1 Technical Design

Dec 14, 2026 · @Ryan

## 1. Overview

Phase 1 builds one generic Ticketing Core API in C# on ASP.NET Core (.NET 10 LTS). It creates, sells, issues and validates tickets for anything with limited capacity, such as a concert, a museum timeslot, a class or a table. Later ticketing or reservation products are built on top of it as clients or modules instead of new backends.

**Design principle:** the core knows only *products with capacity over time*. It does not know about seats, tables or rooms. Anything domain-specific goes into a later phase as an extension (for example a seat-map module that assigns specific units within an allotment).

### Goals

- One versioned REST API covering setup, sale, issuance, validation and after-sale changes
- Zero overselling under concurrent load, enforced by the database rather than application code
- Stateless API instances that scale out horizontally behind a load balancer
- Clean layering, so modules (pricing, payments, channels) can be swapped or extracted later
- Contract-first docs (OpenAPI), so partners and future front ends integrate without reading code

### Non-goals for Phase 1

- Reserved seating or seat maps, dynamic or ML-based pricing, loyalty/memberships
- Multi-region deployment and microservice split (the design keeps the seams for them)
- Any end-user UI beyond Swagger UI and a minimal admin test client

### Scale targets

These are design targets for a deployment of 2 to 4 API instances plus one SQL Server primary and Redis, to be verified by load tests in milestone M6.

| Measure | Phase 1 target |
| --- | --- |
| Sellable units per product slot | up to 50,000 |
| Tickets issued, total | 10 million rows without redesign |
| Read throughput (availability, catalog) | 2,000 requests/s sustained |
| Order commits | 200/s sustained, 500/s burst |
| Availability read latency | p95 under 50 ms (cached) |
| Order commit latency | p95 under 300 ms, excluding the payment provider |
| Validation scan latency | p95 under 100 ms |
| Oversold units | 0 |
| Uptime | 99.9% monthly |

## 2. Architecture

Phase 1 is a **modular monolith**: one deployable API plus one background worker, both stateless, sharing one relational database. Modules (Catalog, Inventory, Pricing, Channels, Orders, Payments, Tickets, Admin, Reporting) talk through application-service interfaces, never through each other's tables. That way any module can later be extracted into its own service without rewriting callers.

*Diagram: Stateless API instances share one database, cache and queue (Phase 1 deployment · API, worker and shared stores)*

Every API instance is identical and keeps no state. SQL Server enforces inventory and ticket rules, Redis holds shared fast state, and the worker handles everything that happens after or outside a request. The two-way link to the payment provider carries payment intents and refunds out, and signed webhooks back in.

### Technology stack

| Concern | Choice | Reason |
| --- | --- | --- |
| Runtime and web | ASP.NET Core on .NET 10 (LTS), controller-based | Long-term support, mature controller model for a large API surface |
| Database | SQL Server 2022 (PostgreSQL also works) | Row-level locking, `rowversion`, strong transactional guarantees |
| Data access | EF Core 10 for writes and admin; Dapper for hot read and inventory paths | EF for productivity, raw SQL where every millisecond and lock matters |
| Cache, distributed locks, rate-limit counters | Redis | Shared state across API instances |
| Messaging | Transactional outbox table, dispatched to RabbitMQ by the worker | Events never lost or sent for rolled-back work |
| Identity | OpenID Connect provider issuing JWTs (Keycloak self-hosted, or Microsoft Entra ID) | Don't build password storage and token issuance yourself |
| Input validation | FluentValidation | Rules kept out of controllers, unit-testable |
| API docs | Microsoft.AspNetCore.OpenApi plus Scalar or Swagger UI | Built-in OpenAPI document generation since .NET 9 |
| Versioning | Asp.Versioning.Mvc | URL-segment versions with OpenAPI per version |
| Rate limiting | Built-in ASP.NET Core rate limiter, Redis-backed partitions | No extra gateway needed in Phase 1 |
| Observability | Serilog structured logs plus OpenTelemetry traces and metrics | Correlate one order across API, DB, worker |
| Payments | Stripe adapter behind `IPaymentGateway` (test mode in Phase 1) | Card data never touches this system |
| Testing | xUnit, Testcontainers (real SQL Server and Redis), k6 load tests | Concurrency bugs only show against a real database |
| Packaging | Docker images plus docker compose; any container host | Same image on a laptop, home server or cloud |

Application services are called directly, without a mediator library. That keeps call stacks readable and avoids a licensed dependency.

### Solution structure

```
src/
  Ticketing.Api             controllers, auth, versioning, rate limits, OpenAPI, middleware
  Ticketing.Application     use-case services, DTOs, validators, ports (interfaces)
  Ticketing.Domain          entities, value objects, domain rules; no dependencies
  Ticketing.Infrastructure  EF Core DbContext, Dapper queries, Redis, Stripe, outbox
  Ticketing.Worker          hold expiry, outbox dispatch, webhooks, report rollups
tests/
  Ticketing.UnitTests
  Ticketing.IntegrationTests   Testcontainers: SQL Server + Redis
  load/                        k6 scripts
```

Dependencies point inward only: Api and Worker → Application → Domain. Infrastructure implements Application's interfaces and is wired up by dependency injection at startup.

### Request pipeline

Every request passes the same middleware order: correlation ID → exception handler (RFC 9457 problem details) → HTTPS/HSTS → authentication → rate limiter → authorization → API version resolution → model validation → controller → application service → repository/SQL. Controllers stay thin: map HTTP to a command, call one service method, map the result to a response.

## 3. Core domain model

The model has one sellable abstraction: a **Product** runs as dated **Slots**, and each slot has **Inventory** that orders draw from. Concerts, timed admissions, classes and reservations differ only in configuration.

| Entity | What it is | Key fields |
| --- | --- | --- |
| Organization | The tenant that owns everything below | Id, Name, Status |
| Venue | Where slots happen | Id, OrgId, Name, TimeZone, MaxCapacity |
| Product | Anything sellable: event, admission, class, reservation type | Id, OrgId, VenueId, Name, Kind, Status (Draft, Published, Archived) |
| Slot | One dated occurrence of a product | Id, ProductId, StartsAt, EndsAt, SalesOpenAt, SalesCloseAt, Status |
| TicketType | A variant buyers choose (Adult, Child, VIP) | Id, ProductId, Name, BasePrice, MinQty, MaxQty |
| InventoryPool | Capacity for one slot, optionally per channel | Id, SlotId, ChannelId (null = shared), Capacity, Held, Sold, RowVersion |
| PriceRule | Adjusts base price by channel, date, quantity or code | Id, ProductId, Type, Conditions, Adjustment, Priority, ValidFrom, ValidTo |
| Channel | Where sales come from (Web, POS, Kiosk, Partner) | Id, OrgId, Type, PartnerId, Status |
| Partner | An external reseller or integrator | Id, OrgId, Name, Status, WebhookUrl, CommissionRate |
| Hold | Temporary reservation of units with expiry | Id, PoolId, Quantity, ExpiresAt, Status, CartId |
| Cart / Order | The purchase: cart becomes order at checkout | Id, ChannelId, CustomerRef, Status, Total, Currency, IdempotencyKey |
| OrderLine | One ticket type and quantity in an order | Id, OrderId, SlotId, TicketTypeId, Quantity, UnitPrice, PriceBreakdown |
| Payment | One attempt with the payment provider | Id, OrderId, ProviderRef, Amount, Status |
| Ticket | One admission unit, issued after payment | Id, OrderLineId, Code, Status, ValidFrom, ValidTo, Version |
| Redemption | One scan attempt, accepted or rejected | Id, TicketId, DeviceId, Result, ScannedAt |
| Refund | Money returned against a payment | Id, PaymentId, Amount, Reason, Status |
| AuditEntry | Who changed what, and when | Id, ActorId, Entity, EntityId, Action, Before, After, At |
| OutboxMessage | Event waiting to be published | Id, Type, Payload, OccurredAt, DispatchedAt |

### Modeling rules

- Every row carries `OrganizationId`. Phase 1 runs one organization, but multi-tenancy later needs no migration.
- IDs are GUID version 7 (`Guid.CreateVersion7()`). They are time-ordered, so inserts don't fragment the clustered index, and they aren't guessable like integers.
- Money is `decimal(19,4)` plus an ISO 4217 currency code, never floating point. All timestamps are UTC `datetimeoffset`; the venue time zone is applied only for display and sales windows.
- Orders, tickets and payments are never hard-deleted. State changes (void, refund, exchange) are new states plus audit rows, so the history always reconciles.
- `OrderLine.UnitPrice` and `PriceBreakdown` are frozen at checkout. Later price-rule edits never change a sold order.

## 4. API surface

All endpoints live under `/api/v1`. They are grouped into thin controllers by resource, and each controller maps to one application service.

### Controllers and endpoints

| Controller | Main endpoints | Called by |
| --- | --- | --- |
| VenuesController | `POST/GET/PUT /venues`, `GET /venues/{id}` | Admin |
| ProductsController | `POST/GET /products`, `PUT /products/{id}`, `POST /products/{id}/publish`, `POST /products/{id}/archive` | Admin |
| SlotsController | `POST /products/{id}/slots` (bulk), `GET /products/{id}/slots?from=&to=`, `PATCH /slots/{id}`, `POST /slots/{id}/cancel` | Admin, sales clients (read) |
| TicketTypesController | `POST/GET/PUT /products/{id}/ticket-types` | Admin |
| PriceRulesController | `POST/GET/PUT/DELETE /products/{id}/price-rules` | Admin |
| InventoryController | `GET /slots/{id}/availability`, `PUT /slots/{id}/capacity`, `PUT /slots/{id}/allotments` | Sales clients, Admin |
| ChannelsController | `POST/GET/PUT /channels` | Admin |
| PartnersController | `POST/GET /partners`, `POST /partners/{id}/credentials` (issue or rotate), `PUT /partners/{id}/webhook` | Admin |
| QuotesController | `POST /quotes`: price a basket without holding inventory | Sales clients, partners |
| CartsController | `POST /carts`, `POST /carts/{id}/items` (places a hold), `DELETE /carts/{id}/items/{itemId}`, `GET /carts/{id}` | Sales clients, partners |
| OrdersController | `POST /carts/{id}/checkout`, `GET /orders/{id}`, `GET /orders?status=&from=` | Sales clients, partners, Admin |
| PaymentWebhooksController | `POST /webhooks/payments/{provider}` | Payment provider only |
| TicketsController | `GET /orders/{id}/tickets`, `GET /tickets/{id}`, `GET /tickets/{id}/barcode` (PNG or PDF) | Sales clients, partners |
| RedemptionsController | `POST /redemptions`, `POST /redemptions/batch` (offline sync), `GET /slots/{id}/manifest` | Scanner devices |
| AfterSaleController | `POST /orders/{id}/refunds`, `POST /tickets/{id}/void`, `POST /orders/{id}/exchanges` | Admin, support, partners (scoped) |
| UsersController | `POST/GET /users`, `PUT /users/{id}/roles`, `POST /users/{id}/disable` | Admin |
| ReportsController | `GET /reports/sales`, `GET /reports/reconciliation`, `GET /reports/redemptions` | Admin, finance, partners (own data) |
| AuditController | `GET /audit?entity=&entityId=` | Admin |

### Conventions

Conventions are rules every endpoint follows the same way. They let a client written against one endpoint work against all of them, and they stop retries, stale edits, rounding and large result sets from causing bugs at scale.

#### JSON shape

- **Rule:** property names in camelCase, timestamps in ISO 8601 UTC (`2026-12-19T00:30:00Z`), money as an object with a string amount: `{ "amount": "25.00", "currency": "USD" }`.
- **Example:** a slot returns `"startsAt": "2026-12-19T00:30:00Z"`, which is 7:30 PM Eastern on Dec 18. The client converts it for display using the venue's time zone.
- **Why it matters:** camelCase is the JavaScript norm, so web and mobile clients map responses without translation. UTC removes ambiguity across time zones and daylight-saving changes; local times are converted only for display. Money is a string because JSON numbers become floating point in most languages, where `0.1 + 0.2` is `0.30000000000000004`. A string carries the exact decimal, and the client parses it with a decimal type. The currency code travels with every amount, so a multi-currency system later needs no format change.

#### Cursor pagination

- **Rule:** list endpoints take `?limit=50&cursor=...` and return `{ "items": [...], "nextCursor": "eyJpZCI6..." }`. A null `nextCursor` means the end. The maximum `limit` is 200.
- **Example:** a partner syncing 100,000 orders calls `GET /orders?limit=200`, then repeats the call with each `nextCursor` until it's null.
- **Why it matters:** offset paging (`?page=500`) makes the database count past and discard every earlier row, so page 500 is far slower than page 1. If new orders arrive mid-scan, offsets shift and the client skips or repeats rows. A cursor encodes the last row seen (its time-ordered ID), so each page is an index seek, equally fast at any depth, and unaffected by inserts.

#### Idempotency keys

- **Rule:** `POST` requests that create or move money or inventory (carts, checkout, refunds, voids, exchanges) require an `Idempotency-Key` header, a unique value such as a UUID generated by the client per action. The server stores the key with its response for 24 hours.
- **Example:** a phone on bad Wi-Fi sends checkout, the server creates the order, and the response is lost. The app retries with the same key and gets back the original order, not a second order and a second charge.
- **Why it matters:** networks fail after the server has acted but before the client hears back, and the client can't tell the difference. Without a key, every retry is a possible double booking or double charge. With one, retrying is always safe: the same key with the same body returns the stored result, the same key with a different body is rejected with `422`, and a key still being processed returns `409`.

#### Optimistic concurrency on admin edits

- **Rule:** `GET` on an editable resource returns an `ETag` header taken from the row's `RowVersion`. `PUT` or `PATCH` must send it back in `If-Match`. If the row changed in between, the server returns `412 Precondition Failed`.
- **Example:** two managers open the same showing. One changes capacity to 180, the other changes the end time. The second save is rejected with `412`, and that manager reloads and sees the first change before saving again.
- **Why it matters:** without this, the last save silently wins and overwrites someone else's edit (a lost update). Optimistic means nothing is locked while someone looks at a form; conflicts are only detected at save time. That fits admin screens, where conflicts are rare and holding locks while users think would block everyone else.

#### Status codes

| Code | Meaning | Example |
| --- | --- | --- |
| `201 Created` | A new resource exists; `Location` header points to it | Cart created |
| `202 Accepted` | Work has started but isn't finished | Checkout waiting on payment; report job queued |
| `400 Bad Request` | The request can't be parsed | Malformed JSON |
| `401 Unauthorized` | Missing or invalid token | Expired JWT |
| `403 Forbidden` | Valid token, not allowed | Gate staff calling a refund endpoint |
| `404 Not Found` | Doesn't exist, or the caller may not see it | Partner requesting another partner's order |
| `409 Conflict` | Valid request that conflicts with current state | Sold out; refunding an already-refunded ticket |
| `412 Precondition Failed` | Stale `If-Match` ETag | Concurrent admin edit |
| `422 Unprocessable Content` | Well-formed but fails validation | Quantity 0; end time before start time |
| `429 Too Many Requests` | Rate limit hit; see `Retry-After` | Partner exceeding its tier |

**Why it matters:** clients decide what to do from the code before reading the body. `409` means "show the user, maybe pick another time". `412` means "reload and retry". `422` means "fix the input". `429` and `503` mean "wait and retry". `401` means "refresh the token". Precise codes let one shared client library handle every endpoint the same way, and they keep monitoring honest: a spike in `409` on a popular showing is normal sell-out traffic, while a spike in `5xx` is a real failure.

### Error format

All errors use RFC 9457 problem details, with a stable machine-readable `code` and the trace ID for support:

```json
{
  "type": "https://docs.example.com/errors/insufficient-inventory",
  "title": "Not enough inventory",
  "status": 409,
  "code": "INVENTORY_INSUFFICIENT",
  "detail": "Requested 4, available 2 for slot 01J...",
  "traceId": "00-4bf92f3577b34da6...-01"
}
```

### Versioning

- URL-segment versioning (`/api/v1/...`) through Asp.Versioning.Mvc, with the version reported in an `api-supported-versions` response header.
- Additive changes (new fields, new endpoints) do not bump the version. Removing or renaming anything, or changing meaning, creates `v2`.
- A superseded version stays live for at least 12 months. Its responses carry `Deprecation` and `Sunset` headers, and partners get notice by email and webhook.

### OpenAPI documentation

- One OpenAPI 3.1 document per version, generated by `Microsoft.AspNetCore.OpenApi` at `/openapi/v1.json`. Interactive docs via Scalar (or Swagger UI) at `/docs`.
- XML doc comments, request/response examples and error codes are included for every endpoint. Both security schemes are declared: Bearer JWT and partner API key.
- `/docs` is open in development and staging, and requires an admin login in production.
- CI exports the spec as a build artifact and fails the build on unintended breaking changes (diffing against the last release with oasdiff). Partner SDKs can later be generated from it with Kiota or NSwag.

## 5. Authentication, authorization and rate limiting

The API never stores passwords. An external OpenID Connect provider issues short-lived JWTs, and the API validates them against the provider's published keys (JWKS) and enforces roles, scopes and data ownership.

### Who calls the API, and how they prove it

| Caller | Flow | Token contents |
| --- | --- | --- |
| Staff (admins, box office, finance) | OIDC authorization code with PKCE; 15-minute access token plus refresh token | `sub`, `org_id`, `roles` |
| First-party sales apps (web store, kiosk backends) | OAuth client credentials from the app's server side; buyers can check out as guests | `client_id`, `org_id`, `channel_id`, scopes |
| Partners | OAuth client credentials, one client per partner, secrets rotated through `POST /partners/{id}/credentials` | `client_id`, `partner_id`, `channel_id`, scopes |
| Scanner devices | Registered device client with credentials scoped to one venue | `device_id`, `venue_id`, `tickets:redeem` |
| Payment provider webhooks | No JWT: HMAC signature check (for example `Stripe-Signature`) plus timestamp tolerance | n/a |

Token validation checks issuer, audience, signature, expiry (30-second clock skew) and `org_id`. Secrets and signing keys live in environment-injected secret stores (Docker secrets locally, a key vault in the cloud), never in `appsettings.json`.

### Authorization

Authorization uses named ASP.NET Core policies that combine a role or scope with a data-ownership check.

| Role | Can do |
| --- | --- |
| OrgAdmin | Everything in the organization, including users and partners |
| ProductManager | Venues, products, slots, ticket types, prices, capacity |
| BoxOffice | Sell, look up orders, reissue tickets |
| Support | Look up orders; refunds, voids and exchanges up to a configured amount |
| Finance | Reports, reconciliation, refunds of any amount |
| GateStaff | Redeem tickets and read manifests at assigned venues |
| Partner (machine) | Quote, cart, checkout, own orders and tickets, own reports |

- **Scopes** gate machine clients: `catalog:read`, `catalog:write`, `orders:write`, `tickets:redeem`, `reports:read`, `users:manage`.
- **Data ownership** is enforced in the data layer, not only in controllers. EF Core global query filters always apply `OrganizationId`, and for partner tokens also `ChannelId`. A partner asking for another partner's order gets `404`, not `403`, so IDs can't be probed.
- Sensitive actions (refunds, voids, capacity changes, role changes) always write an `AuditEntry` with the actor's identity.

### Rate limiting

Limits are partitioned by `client_id` (or by IP for unauthenticated calls) using the built-in ASP.NET Core rate limiter. Counters live in Redis, so a client's limit holds across every API instance.

| Policy | Applies to | Default limit |
| --- | --- | --- |
| `anonymous` | Unauthenticated requests, per IP | 60/min |
| `read` | Catalog, availability, order lookups | 600/min per client, token bucket |
| `cart` | Cart and hold operations | 120/min per client |
| `checkout` | Checkout, refunds, exchanges | 30/min per client |
| `redeem` | Redemption endpoints | 20/s per device, burst 50 (gate rushes) |
| `reports` | Report endpoints | 2 concurrent requests per client |

- Rejected requests get `429` with a `Retry-After` header. Every response carries `RateLimit-Limit`, `RateLimit-Remaining` and `RateLimit-Reset`.
- Per-partner overrides (a bigger reseller gets a higher tier) are stored on the Partner record and loaded into the limiter partition.
- Volumetric abuse (floods, bots) is stopped earlier, at a reverse proxy or CDN in front of the API. The in-app limiter protects fairness between legitimate clients.

## 6. Availability and inventory service

Overselling is prevented by one rule: **inventory only changes through a single conditional SQL statement that checks and writes in one step**, backed by a database constraint. Application code never reads a count, decides, and then writes it back.

### Inventory counters

Each `InventoryPool` row holds three counters: `Capacity`, `Held` and `Sold`. Available = Capacity − Held − Sold. A check constraint makes overselling impossible even if application code has a bug:

```sql
ALTER TABLE InventoryPool ADD CONSTRAINT CK_Inventory_Bounds
  CHECK (Held >= 0 AND Sold >= 0 AND Held + Sold <= Capacity);
```

### Placing a hold

Adding an item to a cart runs this statement and inserts the `Hold` row in the same transaction. Zero rows affected means not enough inventory, and the API returns `409 INVENTORY_INSUFFICIENT`.

```sql
UPDATE InventoryPool
SET    Held = Held + @Qty
OUTPUT inserted.Capacity - inserted.Held - inserted.Sold AS Remaining
WHERE  Id = @PoolId
  AND  Capacity - Held - Sold >= @Qty;
```

The row lock lasts only for this one statement, a few milliseconds, so thousands of buyers can contend for one slot without serializing the whole system. The database runs with `READ_COMMITTED_SNAPSHOT` on, so readers never block writers.

### Hold lifecycle

| Transition | Trigger | Counter change |
| --- | --- | --- |
| Active → Converted | Payment confirmed | Held − qty, Sold + qty |
| Active → Released | Item removed or cart abandoned | Held − qty |
| Active → Expired | `ExpiresAt` passed | Held − qty |

- Every transition first updates the Hold with `WHERE Status = 'Active'`, and only adjusts counters if that update hit one row. A hold can never be released twice or released after it converted.
- Default hold time is 10 minutes, configurable per product. Starting checkout extends it once, to 15 minutes, to cover the payment step.
- The worker sweeps expired holds every 15 seconds in batches of 500, using an index on `(Status, ExpiresAt)`. Checkout also checks expiry itself, so a slow sweep never lets an expired hold convert.

### Channel allotments

- A slot has one shared pool (`ChannelId = null`) and optional dedicated pools per channel, for example 500 units reserved for a tour-operator partner.
- A sale draws from the channel's own pool first, then from the shared pool if the allotment allows fallback.
- An allotment can have a release time (for example 48 hours before the slot). The worker then moves unsold units back to the shared pool in one transaction.

### Capacity rules

- Capacity can be raised at any time. Lowering it is the same conditional update as a hold: it fails if `Held + Sold` would exceed the new capacity, and the admin sees how many units are committed.
- Sales windows (`SalesOpenAt`, `SalesCloseAt`), per-order minimum/maximum quantity, and per-customer limits are checked before the hold statement runs.
- Venue-level limits (for example a building limit across overlapping slots) are checked at slot creation in Phase 1, not on every sale.

### Availability reads

- `GET /slots/{id}/availability` is served from Redis with a 2-second TTL. Each inventory change also publishes an event that evicts the key. Reads hit SQL at most about once every 2 seconds per slot, however many shoppers are browsing.
- A displayed count is advisory; the hold statement is the only authority. A buyer who sees "2 left" may still get `409`, and clients must handle that.
- Public channels can be configured to show bands (Available, Limited, Sold out) instead of exact counts.

### When one slot gets very hot

Phase 1's single-row design handles the scale targets. For a huge on-sale (tens of thousands of buyers in the first minute), Phase 2 options are kept open: split one pool into N sub-pool rows that buyers are spread across, a Redis-based pre-reservation counter in front of SQL, and a virtual waiting room that admits buyers at a controlled rate.

## 7. Pricing engine

Pricing is a pure, deterministic function: given a basket, channel, date and promo code, it always returns the same itemized price and touches no database. That makes it fast, cacheable and easy to unit-test exhaustively.

```csharp
public interface IPricingEngine
{
    PriceQuote Calculate(PricingContext context); // basket, channel, buyer, promo, "now"
}

public interface IPriceRule
{
    PricingStage Stage { get; }
    int Priority { get; }
    bool AppliesTo(PricingContext context, LineItem line);
    LineItem Apply(PricingContext context, LineItem line);
}
```

### Pipeline

Rules run in fixed stages. Inside a stage they run by `Priority`, and a rule marked non-stackable stops later rules in its stage.

1. **Base price** from the TicketType
2. **Channel rule:** price override or net rate for a channel or partner
3. **Date rule:** early bird, peak or off-peak days, day-of-week or time-of-day
4. **Quantity tier:** for example 10% off at 5 or more tickets
5. **Promo code:** percentage or fixed discount, with validity window, total-use and per-customer limits
6. **Fees:** per-ticket and per-order service fees, fixed or percentage
7. **Tax:** a rate per venue jurisdiction, inclusive or exclusive. Phase 1 uses configured rates; a tax-service integration fits behind the same stage later.

Each stage adds a line to the item's breakdown. Amounts round to the currency's minor unit at every step (`MidpointRounding.AwayFromZero`), and the order total is the sum of the rounded lines, so totals always reconcile to the cent.

### Quote to checkout

- `POST /quotes` and the cart both call the same engine, so displayed prices match charged prices.
- Checkout prices the basket one final time. If the total differs from what the cart showed (a rule expired in between), checkout returns `409 PRICE_CHANGED` with the new quote, instead of silently charging more.
- The final breakdown is frozen as JSON on each `OrderLine`. Later rule edits never change a sold order, and refunds use the frozen amounts.
- Promo-code use counts are incremented with the same atomic conditional update as inventory, so a 100-use code can't be used 101 times.

### Performance and extension

- A product's rules are loaded once and cached in memory and Redis, keyed by product and rule-set version. Every rule edit bumps the version. Pricing a basket is then CPU-only, well under a millisecond.
- New pricing behavior (dynamic pricing, memberships, bundles) is a new `IPriceRule` class registered in DI, with no changes to the pipeline or the API.

## 8. Channel management

Every sale belongs to exactly one channel. The channel is read from the caller's token (`channel_id` claim), never from the request body, so a client can't claim another channel's prices or inventory.

### Channel types

Web, Mobile, BoxOffice (point of sale), Kiosk, Partner (external reseller or OTA), and Internal (complimentary and staff tickets, always zero-priced and audited).

### Per-channel configuration

| Setting | Effect |
| --- | --- |
| Catalog | Which products and ticket types this channel may sell |
| Pricing | Channel price overrides or partner net rates (pricing stage 2) |
| Allotment | Dedicated inventory per slot, fallback to shared pool on or off, release-back time |
| Sales window offset | For example, a partner stops selling 24 hours before the slot |
| Payment mode | `Collected`: buyer pays through our gateway. `OnAccount`: partner collected payment and is invoiced through reconciliation. |
| Order limits | Maximum tickets per order, hold duration override |
| Rate-limit tier | Overrides the default limits in section 5 |
| Status | Active or Suspended. Suspending rejects new carts immediately; tickets already sold stay valid. |

### Outbound webhooks

Partners and first-party apps can subscribe to events instead of polling:

- Events: `order.confirmed`, `order.refunded`, `ticket.voided`, `ticket.exchanged`, `slot.changed`, `slot.cancelled`.
- Each delivery has a unique event ID (receivers deduplicate on it) and an `X-Signature` header: HMAC-SHA256 of the body with the subscriber's secret.
- Deliveries come from the outbox through the worker. Failed deliveries retry with exponential backoff for up to 24 hours, then go to a dead-letter list that admins can inspect and replay.
- A slot cancellation fans out to every channel that sold tickets for it.

## 9. Order pipeline and payment integration

A purchase moves cart → hold → payment → confirmation. Payment happens at an external provider that can't join a database transaction, so the pipeline is a **saga**: each local step commits on its own, and each failure has a defined compensating step. Nothing is left half-done.

### Happy path

1. **Create cart:** `POST /carts` with an `Idempotency-Key`, and the `slotId` it is for when data is split over several databases (ADR 0017). The cart is bound to the caller's channel.
2. **Add items:** `POST /carts/{id}/items` prices the line and places a hold (section 6). The cart lives as long as its holds.
3. **Checkout:** `POST /carts/{id}/checkout` checks every hold is still active and reprices (`409 PRICE_CHANGED` if the total moved). In **one database transaction** it then creates the Order (`PendingPayment`) and its OrderLines with frozen prices, and extends the holds to 15 minutes.
4. **Payment intent:** after that commit, the API asks the provider for a payment intent, using the order ID as the provider's idempotency key. It returns `202` with the provider's client secret.
5. **Buyer pays:** the client app collects the card in the provider's hosted fields (for example Stripe Payment Element). Card data goes straight to the provider and never touches this API.
6. **Confirmation webhook:** the provider calls `POST /webhooks/payments/stripe`. The API verifies the signature, stores the event in an inbox table (duplicates are ignored by event ID) and returns `200`. Then, in **one transaction**: Payment `Succeeded`, holds `Converted` (Held → Sold), Order `Confirmed`, tickets issued (section 10), and an `order.confirmed` outbox event.
7. **Client learns the result** from `GET /orders/{id}`, or from the `order.confirmed` webhook for partners.

`OnAccount` partner channels and zero-total orders skip steps 4 to 6 and confirm inside the checkout transaction.

### Failure handling

| Situation | Handling |
| --- | --- |
| Card declined | Payment `Failed`; the order stays `PendingPayment` so the buyer can retry while holds last |
| Buyer abandons | Holds expire; worker sets the order to `Expired` and releases inventory |
| Payment succeeds after holds expired (late webhook) | Try to re-take the inventory with the atomic hold statement. If it's gone, refund automatically, set `RefundedUnavailable` and notify. Never oversell to keep a payment. |
| Webhook never arrives | Worker reconciler polls the provider for orders `PendingPayment` longer than 10 minutes and applies the real status |
| Client times out on checkout | Retry with the same `Idempotency-Key` returns the same order and intent, never a second charge |
| API instance crashes mid-step | Each step is a committed transaction; idempotency keys plus the reconciler finish or compensate on restart |

### Order states

- `PendingPayment` → `Confirmed` → `PartiallyRefunded`, `Refunded` or `Cancelled`
- `PendingPayment` → `Expired`, or `RefundedUnavailable` for a late payment

Only the transitions above are legal. The `Order` entity enforces them, and an illegal transition returns `409 INVALID_STATE`.

### Payment gateway abstraction

```csharp
public interface IPaymentGateway
{
    Task<PaymentIntentResult> CreateIntentAsync(Order order, string idempotencyKey, CancellationToken ct);
    Task<PaymentStatus> GetStatusAsync(string providerRef, CancellationToken ct);
    Task<RefundResult> RefundAsync(string providerRef, Money amount, string idempotencyKey, CancellationToken ct);
    WebhookEvent VerifyAndParseWebhook(string body, IHeaderDictionary headers);
}
```

- Phase 1 ships a Stripe adapter (test mode) and a fake in-memory adapter for integration tests. A second provider is a new adapter only.
- Only provider references, amounts and statuses are stored. No card numbers, CVVs or bank details, which keeps PCI scope at the smallest level (SAQ A).
- Amounts go to the provider in minor units (cents) as integers, converted once at the boundary.

## 10. Ticket issuance and validation

A ticket is one admission unit with an unguessable code, issued inside the same transaction that confirms payment. Redeeming it is a single atomic update, so two gates can never admit the same ticket.

### Issuance

- One `Ticket` row per unit: an order line of 4 adults issues 4 tickets, each redeemable, voidable and refundable on its own.
- **Code:** 128 random bits from `RandomNumberGenerator`, Base32-encoded, unique-indexed. It is never derived from the ticket ID or a sequence.
- **Signed barcode payload:** the QR holds a compact token (ticket ID, slot ID, validity window, version) signed with the organization's ECDSA P-256 key. Scanners holding the public key can verify a ticket with no network connection.
- **Validity window:** `ValidFrom`/`ValidTo` come from the slot plus a configurable entry window (for example 30 minutes before start until end). `MaxRedemptions` (default 1) supports multi-entry and multi-day passes with no special code.
- **Reissue:** a lost or forwarded ticket is reissued by incrementing `Version`. The new barcode replaces the old one, and scanning the old one returns `Superseded`.
- **Delivery:** `GET /orders/{id}/tickets` returns ticket data; `GET /tickets/{id}/barcode` renders a QR PNG or a PDF. The worker can email tickets on `order.confirmed`. Wallet passes are Phase 2.

Ticket statuses: `Issued` → `Redeemed` (or partially used for multi-entry), and `Issued` → `Voided`, `Refunded` or `Exchanged`.

### Online validation

`POST /redemptions` takes the scanned token or code, `deviceId` and optional `gate`, and runs:

```sql
UPDATE Tickets
SET    RedemptionCount = RedemptionCount + 1,
       Status = CASE WHEN RedemptionCount + 1 >= MaxRedemptions THEN 'Redeemed' ELSE Status END
WHERE  Code = @Code AND Version = @Version AND Status = 'Issued'
  AND  RedemptionCount < MaxRedemptions
  AND  @Now BETWEEN ValidFrom AND ValidTo
  AND  SlotId IN (SELECT Id FROM Slots WHERE VenueId = @DeviceVenueId);
```

One row updated means admit. Zero rows means a second lookup explains why. Rejection is a normal outcome, not an error, so the response is always `200` with a result:

| Result | Meaning |
| --- | --- |
| `Accepted` | Admit; includes ticket type and remaining entries |
| `AlreadyRedeemed` | Includes first scan time and gate |
| `Voided` / `Refunded` / `Superseded` | Ticket no longer valid |
| `NotYetValid` / `Expired` | Outside the entry window |
| `WrongVenue` / `WrongSlot` | Valid ticket, wrong place or time |
| `NotFound` / `InvalidSignature` | Not a ticket from this system |

Every scan, accepted or not, writes a `Redemption` row for audit and gate reporting. A `dryRun=true` flag lets support check a ticket without using it, and an admin can undo a redemption (audited).

### Offline validation

- Before doors open, scanners download `GET /slots/{id}/manifest`: ticket IDs, versions and statuses for the slot, with `?since=` deltas every few seconds while online.
- Offline, a scanner verifies the barcode signature and checks its local manifest and local scan log, then queues the scan.
- On reconnect, `POST /redemptions/batch` uploads queued scans. If two offline gates admitted the same ticket, the earliest scan wins and the duplicate is flagged in the redemption report.

## 11. Exchanges, refunds and voids

All three are state changes on tickets that already exist, never deletions. Each one requires an `Idempotency-Key`, is checked against role and amount limits, writes an audit entry and emits an event. By default none of them applies to a ticket that has already been redeemed.

| Action | Money | Inventory | Ticket result |
| --- | --- | --- | --- |
| Refund | Returned to the original payment, minus any policy fee | Returned to the pool if the slot is still in the future | `Refunded` |
| Void | None | Returned only if configured | `Voided` |
| Exchange | Difference collected or returned | Taken on the new slot, released on the old one | Old ticket `Exchanged`; new ticket `Issued` |

### Refunds

- `POST /orders/{id}/refunds` names whole tickets (or a line) and a reason. The amount comes from each line's frozen price breakdown, never from current prices.
- **Policy per product:** refundable until a cutoff (for example 24 hours before the slot) and an optional refund fee. Support can override within their amount limit; Finance has no limit.
- **Steps:** (1) one transaction marks tickets `Refunded`, returns inventory, creates a `Refund` as `Pending`, and writes an outbox event; (2) the gateway refund is called with the refund ID as idempotency key; (3) the provider result sets the refund `Succeeded` or `Failed`. A failed refund goes to a finance queue; the tickets stay invalid because money is owed, not tickets.
- The order becomes `PartiallyRefunded` or `Refunded`. For `OnAccount` partner channels no gateway is called; a credit appears in that partner's reconciliation.

### Voids

- `POST /tickets/{id}/void` with a required reason code (issued in error, fraud, complimentary withdrawn). It invalidates the ticket with no money movement. Pair it with a refund when money must go back.
- **Slot cancellation** (`POST /slots/{id}/cancel`) is the bulk case. The worker voids every ticket and refunds every order for the slot in batches of 100, then sends `slot.cancelled` to every channel that sold it. Progress can be read back through the admin API.

### Exchanges

`POST /orders/{id}/exchanges` takes the tickets to give up and the target slot and ticket type:

1. Place a hold on the target slot with the normal atomic hold. If there's no inventory, return `409`; the original tickets are untouched.
2. Price the new tickets with the pricing engine and compare to the frozen old price, applying the product's exchange fee.
3. If the buyer owes money, collect it through the same payment saga as checkout. If they're owed money, refund the difference. If the prices match, continue directly.
4. In one transaction: old tickets become `Exchanged` and their units go back to the old pool; the hold converts on the new pool; new tickets are issued with `ExchangedFromTicketId` set; new order lines are added to the same order.

The chain of `ExchangedFromTicketId` links lets support and reporting trace any ticket back to the original sale.

## 12. Administration

Admins run everything through the same versioned API as sales clients, under admin roles. Phase 1 has no separate admin backend, so any future admin UI is just another client.

### Event, venue and product setup

1. **Venue:** name, time zone, maximum capacity.
2. **Product** in `Draft`: kind, description, venue, default capacity per slot, refund and exchange policy.
3. **Ticket types and price rules** (section 7).
4. **Slots:** created singly or in bulk from a recurrence rule (for example every 30 minutes from 9:00 to 17:00, daily for 90 days). Large batches run as a worker job. Each slot gets its inventory pool from the product's default capacity.
5. **Channels and allotments** (section 8).
6. **Publish:** `POST /products/{id}/publish` checks the product is sellable (at least one ticket type, a price, one future slot, capacity above zero) and sets it to `Published`.

After tickets are sold, a slot can't be deleted, only cancelled (section 11). Changing a sold slot's time sends `slot.changed` to every channel that sold it.

### Capacity rules

Capacity is enforced by the inventory service (section 6). Admins get `GET /slots/{id}/availability?detail=true`, which shows Capacity, Held and Sold per pool, plus capacity raises and lowers, allotment edits and sales-window changes. Every change is audited.

### User and role management

- Identities live in the OIDC provider. The API keeps an `AppUser` record per person: provider subject ID, organization, roles, venue assignments and status.
- `POST /users` invites a user through the provider. `PUT /users/{id}/roles` changes roles (OrgAdmin only). The last OrgAdmin can't be removed.
- `POST /users/{id}/disable` revokes sessions at the provider. The API also caches user status for at most 60 seconds, so a disabled user is locked out within a minute even if their token hasn't expired.
- Multi-factor authentication is required at the provider for OrgAdmin, Finance and Support.

### Partner onboarding

1. Create the **Partner**: legal name, contacts, payment mode (`Collected` or `OnAccount`), commission or net rates.
2. Create its **Channel**: catalog, allotments, sales-window offset, rate-limit tier.
3. **Issue credentials:** client ID and secret, with the secret shown once and stored hashed at the provider.
4. The partner **builds against staging**, a full copy of the API with Stripe in test mode, using the OpenAPI docs.
5. **Register the webhook** URL and secret, and send a test event.
6. **Activate**: the channel goes `Active`. It can be suspended or have credentials rotated at any time.

### Reporting and reconciliation

Reports read from summary tables, not from transactional ones. The worker consumes order, refund and redemption events and updates daily rollups, so a report never slows down checkout.

| Report | Contents |
| --- | --- |
| Sales | Units, gross, discounts, fees, tax, net, by day, product, slot, channel and ticket type |
| Refunds and voids | Count, amount, reason, actor |
| Redemptions | Scanned versus sold, no-shows, scans by gate and by 15-minute window, duplicate offline scans |
| Inventory utilization | Capacity, sold and held per slot; allotment use per channel |
| Partner statement | Per partner and period: tickets sold, net value, refunds, amount owed or commission due |

- Small reports return JSON directly. Large ones run as jobs: `POST /reports/{type}` returns `202` and a job ID, and the finished CSV is downloaded from `GET /reports/jobs/{id}`.
- Date filters use the venue's time zone; stored and exported timestamps are UTC.

A daily **reconciliation job** produces three checks, each listing exceptions for Finance:

1. **Payments:** every successful payment and refund in the database is matched to the provider's balance transactions. Missing, extra, or amount-mismatched items are flagged.
2. **Partners:** partner-channel sales times net rate, minus refunds, gives the amount each `OnAccount` partner owes, or the commission due to `Collected` partners.
3. **Inventory:** each pool's `Sold` counter must equal its count of live tickets. Any drift raises an alert, because it means a bug.

## 13. Cross-cutting infrastructure and scalability

The API scales by adding identical stateless instances. Correctness under that scale comes from four shared mechanisms: atomic SQL for inventory and tickets, idempotency keys, the transactional outbox, and Redis for shared fast state.

### Transactional outbox and inbox

- Events are written to `OutboxMessage` in the same transaction as the business change. An event exists if and only if the change committed.
- The worker reads the outbox every second in batches of 100 and publishes to RabbitMQ, which drives webhooks, emails and report rollups.
- Consumers record processed event IDs in an `InboxMessage` table, so redelivered messages are ignored. Delivery is at-least-once; handling is effectively exactly-once.

### Idempotency store

`IdempotencyRecord` (ClientId, Key, RequestHash, Status, ResponseCode, ResponseBody, CreatedAt) has a unique index on (ClientId, Key).

- The same key with the same body returns the stored response.
- The same key with a different body returns `422`; a request still in progress returns `409`.
- Records are deleted after 24 hours by a job that deletes a little every two seconds.

### Caching (Redis, never the source of truth)

| Data | TTL | Invalidation |
| --- | --- | --- |
| Slot availability | 2 s | Evicted on inventory events |
| Catalog (products, slots, ticket types) | 60 s | Evicted on admin edits |
| Price rule sets | Until version changes | Version key bump |
| User status (disabled check) | 60 s | In each API instance's memory, not Redis. Evicted on disable in the instance that did it |
| Rate-limit counters | Window length | n/a |

ASP.NET Core Data Protection keys are also stored in Redis, so every instance can read every other instance's protected data.

### Resilience

- Outbound HTTP (payment provider, webhooks) uses `Microsoft.Extensions.Http.Resilience`: a 10-second timeout, retries with jitter only for idempotent calls, and a circuit breaker.
- SQL uses EF Core's retrying execution strategy for transient errors, wrapped around whole transactions so a retry never repeats half a unit of work.
- Health endpoints: `/health/live` (process up) and `/health/ready`, used by the load balancer and container orchestrator. Readiness reports SQL, Redis and RabbitMQ, but fails only when SQL is unreachable: the API still sells without the other two, and every instance shares them (ADR 0011).

### Observability

- Serilog writes structured JSON logs with a correlation ID on every line. OpenTelemetry traces follow one request from the API through SQL, Redis and the queue into the worker.
- **Business metrics:** holds placed, `409` sold-out rate, orders confirmed, payment failures, refunds, redemptions per minute.
- **System metrics:** request latency by endpoint (p50/p95/p99), outbox lag, hold-expiry lag, queue depth, SQL pool use.
- **Alerts:** 5xx rate above 1%, outbox lag above 30 seconds, any inventory drift, reconciliation exceptions, payment-failure spikes.

### Background worker jobs

| Job | Frequency |
| --- | --- |
| Outbox dispatch | Every 1 s |
| Hold expiry sweep | Every 15 s |
| Webhook delivery and retries | Continuous |
| Allotment release-back | Every 1 min |
| Payment status reconciler | Every 5 min |
| Report rollups | On events, plus a nightly rebuild |
| Daily reconciliation | Daily |
| Idempotency cleanup | Hourly |

The worker can also run as several instances. Each job takes a lock (`sp_getapplock`, ADR 0012) for every pass, so only one instance runs a given job at a time.

### Security baseline

- HTTPS only with HSTS, standard security headers, 1 MB request size limit, parameterized SQL only (EF Core or Dapper parameters).
- Personal data limited to buyer name, email and optional phone. Erasure requests anonymize customer fields but keep financial records.
- Audit entries are append-only. Dependency scanning in CI (`dotnet list package --vulnerable`, Dependabot).

### Database scaling

- **Indexes** on the hot paths: `InventoryPool(SlotId, ChannelId)`, `Hold(Status, ExpiresAt)`, `Ticket(Code)` unique, `Order(ChannelId, CreatedAt)`, `Slot(ProductId, StartsAt)`, `IdempotencyRecord(ClientId, Key)` unique.
- Hot paths (hold, redeem, availability) use Dapper with hand-written SQL; everything else uses EF Core. All I/O is async.
- Migrations run as a pipeline step before deployment, never on application start.
- **Growth path:** scale SQL vertically first; then a read replica for reports; then partition `Ticket` and `Redemption` by slot date; then split modules into services along the boundaries already in place.

### Testing and delivery

- **Unit tests:** domain state machines, the pricing engine, validators.
- **Integration tests** against real SQL Server and Redis in Testcontainers. The key test fires 1,000 parallel holds at a slot with capacity 100 and asserts exactly 100 succeed and the counters reconcile.
- **Load tests:** k6 scripts that check the section 1 targets before each release.
- **CI/CD** (GitHub Actions): build, test, OpenAPI breaking-change diff, container image, deploy to staging, smoke tests, manual promotion to production.

## 14. Phase 1 delivery plan

Phase 1 is built in six milestones, each ending in something demonstrable through Swagger/Scalar and covered by tests. Each milestone depends on the one before it.

1. **M1 Foundation:** solution skeleton, docker compose (SQL Server, Redis, RabbitMQ, Keycloak), CI pipeline, middleware order, problem details, health checks, OpenAPI and versioning, JWT auth, base entities and first migration.
   - Exit: an authenticated endpoint works from `/docs`, and CI is green.
2. **M2 Catalog and admin:** venues, products, bulk slots, ticket types, publish rules, users and roles, audit log.
   - Exit: a product can be created, configured and published entirely through the API.
3. **M3 Inventory and pricing:** pools, holds, expiry sweep, allotments, capacity rules, pricing engine, quotes.
   - Exit: the 1,000-parallel-holds test passes with exactly 100 holds on a 100-unit slot.
4. **M4 Orders and payments:** carts, checkout saga, idempotency store, outbox and inbox, Stripe test-mode adapter, webhook handling, payment reconciler.
   - Exit: an end-to-end purchase succeeds in Stripe test mode, and every row of the failure table in section 9 has a passing test.
5. **M5 Tickets and after-sale:** issuance, signed barcodes, online and offline redemption, refunds, voids, exchanges, slot cancellation.
   - Exit: a ticket can be bought, scanned once, rejected on a second scan, and refunded or exchanged before use.
6. **M6 Channels and production readiness:** channels, partner onboarding, rate limiting, outbound webhooks, reports and reconciliation, dashboards and alerts, k6 load tests.
   - Exit: Phase 1 done criteria below are met.

### Phase 1 done criteria

- Every endpoint in section 4 is implemented and documented in the OpenAPI spec.
- k6 load tests meet the section 1 targets with 2 API instances.
- Concurrency tests show zero oversold units and zero double redemptions.
- A full test day (sales, refunds, exchanges, scans) reconciles with no exceptions.

### Later phases

- **Phase 2, scale and buyer experience:** assigned seats or units on top of pools, wallet passes, a virtual waiting room and pool sharding for big on-sales, buyer accounts, a read replica for reports.
- **Phase 3, products on the core:** vertical apps (for example table or room reservations with party size and duration, memberships, timed attractions) built as clients and extension modules; multi-tenant onboarding; extracting Payments and Tickets into separate services if load requires it.

### Open questions

- SQL Server or PostgreSQL as the final database choice
- Hosting target for staging and production (home server, Azure, or another cloud)
- Which identity provider: self-hosted Keycloak or a managed provider
- How far tax handling goes in Phase 1: flat configured rates, or a tax-service integration
