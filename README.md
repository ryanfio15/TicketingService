# Ticketing Core API

A generic ticketing backend. It creates, sells, issues and validates tickets for anything with
limited capacity: events, timed admissions, classes, tee times, reservations.

The core knows one thing: **products with capacity over time**. A concert and a museum timeslot
differ only in configuration.

**Status:** Phase 1, milestones M1 to M5 complete. M6 (channels and production readiness) is
mostly built, but the load tests have not been run, so the scale targets below are targets, not
measurements. Read [Before you scale](#before-you-scale-known-gaps) before deploying.

## Contents

- [Architecture](#architecture)
- [Quick start](#quick-start)
- [How a sale works](#how-a-sale-works)
- [Request pipeline and middleware](#request-pipeline-and-middleware)
- [Technology](#technology)
- [API overview](#api-overview)
- [Background worker](#background-worker)
- [Event pipeline](#event-pipeline)
- [Databases: local versus scaled](#databases-local-versus-scaled)
- [Scaling in containers](#scaling-in-containers)
- [Configuration reference](#configuration-reference)
- [Before you scale: known gaps](#before-you-scale-known-gaps)
- [Observability](#observability)
- [Testing and CI](#testing-and-ci)
- [Further reading](#further-reading)

## Architecture

A modular monolith with two deployable processes that share the same stores:

- **API** (`Ticketing.Api`): handles HTTP requests. Keeps no durable state, so you can run many.
- **Worker** (`Ticketing.Worker`): background jobs such as hold expiry, webhooks and reports.
  Serves no traffic. One is enough; run two for availability.

```mermaid
flowchart LR
    Clients[Web, POS, partners, scanners] --> LB[Load balancer / ingress]
    LB --> API1[API instance 1]
    LB --> API2[API instance N]

    API1 & API2 --> SQL[(SQL Server<br/>source of truth)]
    API1 & API2 --> Redis[(Redis<br/>cache + rate limits)]
    API1 & API2 -. validate tokens .-> KC[Keycloak / OIDC]
    API1 & API2 <--> Stripe[Stripe]

    Worker[Worker x1 or more] --> SQL
    Worker --> MQ[[RabbitMQ]]
    Worker --> Partners[Partner webhooks]
    Worker --> Stripe
```

What each store is for, and what happens when it is down:

| Store | Holds | If it is lost |
| --- | --- | --- |
| **SQL Server** | Everything durable: catalog, inventory, orders, tickets, outbox, idempotency keys | The service is down. Protect this one. |
| **Redis** | Availability cache (2 s TTL) and rate-limit counters | No data loss. Reads fall back to SQL and rate limits stop being enforced. |
| **RabbitMQ** | Published domain events, in transit | Sales and partner webhooks continue. Broker events wait in SQL Server and are sent when it returns ([details](#event-pipeline)). |
| **Keycloak** | Identities, roles, client credentials | No new logins. Existing tokens work until they expire, provided the instance has already loaded the signing keys. |

The readiness probe follows the same rule: only a SQL Server failure takes an API instance out of
rotation. Redis and RabbitMQ are reported as `Degraded`, so alert on that separately.

### Code layout

```
src/
  Ticketing.Domain          entities and rules; no external dependencies
  Ticketing.Contracts       the records the HTTP surface exchanges; no packages
  Ticketing.Application     use cases, DTOs, ports (interfaces)
  Ticketing.Infrastructure  EF Core, Dapper, Redis, RabbitMQ, Stripe, Keycloak adapters
  Ticketing.Api             controllers, auth, middleware, rate limiting, OpenAPI
  Ticketing.Worker          background jobs
  Ticketing.Admin           organization interface (Blazor WebAssembly)
  Ticketing.Store           shopper storefront (server-rendered Blazor)
  Ticketing.ShardOps        privileged database operations, run by a person
tests/
  Ticketing.UnitTests         no I/O
  Ticketing.IntegrationTests  real SQL Server and Redis through Testcontainers
  load/                       k6 scripts
```

Dependencies point inward: Api and Worker → Application → Domain. Infrastructure implements the
Application layer's interfaces. The two interfaces are clients: they reference `Ticketing.Contracts`
and nothing else of this solution, so neither ships the use cases to a browser
([ADR 0029](docs/design/adr/0029-the-interfaces-are-blazor-clients-of-the-api.md)).

## Quick start

You need the .NET 10 SDK (version pinned in `global.json`) and Docker Desktop. Commands are for
Windows PowerShell.

```powershell
# 1. Start SQL Server, Redis, RabbitMQ and Keycloak
docker compose up -d --wait

# 2. Create the schema, then the development organization and venue
dotnet tool restore
dotnet ef database update -p src/Ticketing.Infrastructure -s src/Ticketing.Api
dotnet run --project src/Ticketing.Api -- --seed

# 3. Run the API
dotnet run --project src/Ticketing.Api
```

In a second window:

```powershell
dotnet run --project src/Ticketing.Worker
```

The interfaces, each in a window of its own. Neither can take money yet: the storefront shows what
is on sale and at what price, and stops before the basket.

```powershell
# Organization interface. Port 5000 because the Keycloak realm already allows ticketing-web to
# redirect there; another port needs a realm change.
dotnet run --project src/Ticketing.Admin --no-launch-profile --urls http://localhost:5000

# Storefront. It sells as a confidential client, so it will refuse to start without
# Store:ClientSecret; appsettings.Development.json supplies the development realm's value.
dotnet run --project src/Ticketing.Store
```

The worker is not optional. Without it, abandoned holds never return to sale and no events or
webhooks go out.

| Local URL | What |
| --- | --- |
| `http://localhost:5000` | Organization interface — sign in with `admin@ticketing.local` / `admin` |
| `http://localhost:5000/organizations` | Platform plane — every organization on the deployment, with `platform@ticketing.local` / `platform` |
| `http://localhost:5002` | Storefront — what is on sale |
| `http://localhost:5070/docs` | Interactive API docs (Scalar) |
| `http://localhost:5070/openapi/v1.json` | OpenAPI document |
| `http://localhost:5070/health/ready` | Readiness, including dependencies |
| `http://localhost:8180` | Keycloak admin (`admin` / `admin`) |
| `http://localhost:15672` | RabbitMQ UI (`ticketing` / `ticketing`) |

Get a token and make a call:

```powershell
$token = (Invoke-RestMethod -Method Post `
    -Uri 'http://localhost:8180/realms/ticketing/protocol/openid-connect/token' `
    -Body @{
        client_id  = 'ticketing-web'
        grant_type = 'password'
        username   = 'admin@ticketing.local'
        password   = 'admin'
    }).access_token

Invoke-RestMethod -Uri 'http://localhost:5070/api/v1/whoami' `
    -Headers @{ Authorization = "Bearer $token" }
```

Payments use an in-memory fake by default. To use Stripe test mode, follow
[docs/demos/m4-stripe-test-mode.md](docs/demos/m4-stripe-test-mode.md). More on the local stack is
in [docker/README.md](docker/README.md).

## How a sale works

An admin sets up a **Venue**, a **Product**, its **Ticket types** and dated **Slots**, then
publishes the product. Each slot has an inventory pool with three counters: `Capacity`, `Held` and
`Sold`.

```mermaid
sequenceDiagram
    participant C as Client
    participant A as API
    participant D as SQL Server
    participant S as Stripe
    participant W as Worker

    C->>A: POST /carts, then /carts/{id}/items
    A->>D: Atomic hold (Held + qty, only if available)
    C->>A: POST /carts/{id}/checkout
    A->>D: Re-price, extend holds, create order (PendingPayment)
    A->>S: Create payment intent
    A-->>C: Client secret
    C->>S: Buyer pays (card never touches this API)
    S->>A: Signed webhook: payment succeeded
    A->>D: Convert holds (Held to Sold)
    A->>D: Confirm order, issue tickets, write outbox event
    W->>D: Read outbox
    W-->>W: Publish to RabbitMQ, deliver partner webhooks
```

At the gate, `POST /redemptions` admits a ticket with one atomic `UPDATE`. Scanners can also
download a manifest, verify signed barcodes offline and upload their scans later.

### What keeps it correct under load

These live in SQL Server, not in application memory, which is why adding API instances is safe:

| Risk | Protection |
| --- | --- |
| Overselling | One conditional `UPDATE ... WHERE Capacity - Held - Sold >= @Quantity`, backed by the `CK_Inventory_Bounds` check constraint |
| Admitting a ticket twice | One conditional `UPDATE` that checks and redeems together |
| A retried request repeating a cart, hold, order, refund, exchange or void | Required `Idempotency-Key`, with a unique index |
| Duplicate payment webhooks | Inbox table, unique on the provider's event ID |
| An event lost or sent for rolled-back work | Outbox row written in the same transaction as the change |
| Two admins overwriting each other | `ETag` / `If-Match` from SQL `rowversion` |
| Price changes affecting sold orders | Prices frozen on the order line at checkout |

## Request pipeline and middleware

Order matters and is set in [Program.cs](src/Ticketing.Api/Program.cs). Every request passes
through:

| # | Middleware | What it does |
| --- | --- | --- |
| 1 | `CorrelationIdMiddleware` | Accepts a valid `X-Correlation-Id` or falls back to the request's trace identifier. Puts it on the response and every log line. |
| 2 | `SecurityHeadersMiddleware` | `nosniff`, `X-Frame-Options: DENY`, `no-referrer` and a deny-all content security policy (relaxed for `/docs` and `/openapi`). |
| 3 | Exception handler | Turns unhandled errors into RFC 9457 problem details. |
| 4 | Serilog request logging | One structured JSON line per request. |
| 5 | HSTS and HTTPS redirect | HSTS outside Development. The container listens on plain HTTP, so terminate TLS at the ingress. |
| 6 | Authentication | Validates the JWT against the OIDC provider: issuer, audience, signature, expiry (30 s clock skew). |
| 7 | `UserStatusMiddleware` | Rejects people this organization has disabled, even if their token is still valid. One SQL read per user request. |
| 8 | `RateLimitTierMiddleware` | Looks up the sales channel's rate-limit tier (cached 60 s per instance). |
| 9 | Rate limiter | Counts requests in Redis so limits hold across all instances. Returns `429` with `Retry-After`. |
| 10 | Authorization | Role and scope policies per endpoint. |

Then, inside MVC: API version resolution → `IdempotencyFilter` (only on `[Idempotent]` endpoints) →
model validation → controller → application service → SQL. Request bodies are capped at 1 MB.

**Rate limits.** Defaults, configurable under `RateLimiting`:

| Policy | Limit | Used by |
| --- | --- | --- |
| `read` | 600/min | Catalog, availability, orders, admin |
| `cart` | 120/min | Carts |
| `checkout` | 30/min | Checkout, refunds, exchanges |
| `redeem` | 50/s | Scans, manifests |
| `reports` | 2 at once | Reports |

Each person and each partner app has its own allowance. Requests with no token are counted by IP
address. Behind a reverse proxy, list it under `TrustedProxies` or they all count as one caller. Payment
webhooks are exempt because they are protected by signature. An `anonymous` policy (60/min) is
defined but no endpoint currently uses it.

**Tenant isolation.** The organization and sales channel come from the token, never the request
body. EF Core query filters add the organization to tenant-owned queries and match nothing when
there is no tenant. Another tenant's record returns `404`, not `403`.

## Technology

| Concern | Choice | Used for |
| --- | --- | --- |
| Runtime | .NET 10, ASP.NET Core controllers | API and worker |
| Database | SQL Server 2022 | Source of truth |
| Data access | EF Core 10 | Admin, orders, general writes. Retries transient errors. |
| | Dapper | Holds, redemption, availability, reports: hand-written SQL |
| Cache and counters | Redis (StackExchange.Redis) | Availability cache, rate limits |
| Messaging | RabbitMQ | Topic exchange `ticketing.events`, published by the worker |
| Identity | Keycloak (any OIDC provider that issues the same claims) | Users, roles, partner clients |
| Payments | Stripe, or an in-memory fake | Payment intents, refunds, webhooks |
| Barcodes | ECDSA P-256 signatures, QRCoder | Signed tickets that verify offline |
| API docs | Microsoft.AspNetCore.OpenApi, Scalar | `/openapi/v1.json`, `/docs` |
| Versioning | Asp.Versioning | `/api/v1/...` |
| Resilience | Microsoft.Extensions.Http.Resilience | Timeouts and circuit breakers on Keycloak and webhook calls |
| Telemetry | Serilog (API), OpenTelemetry | JSON logs, traces and metrics over OTLP |
| Tests | xUnit v3, Testcontainers, Respawn, NSubstitute, Shouldly, k6 | See [Testing](#testing-and-ci) |

All package versions are pinned in [Directory.Packages.props](Directory.Packages.props).

## API overview

All routes are under `/api/v1`. The committed contract is [openapi/v1.json](openapi/v1.json), and CI
fails if the code drifts from it.

| Area | Main routes |
| --- | --- |
| Catalog | `/venues`, `/products`, `/products/{id}/slots`, `/products/{id}/ticket-types`, `/products/{id}/price-rules` |
| Inventory | `/slots/{id}/availability`, `/slots/{id}/capacity`, `/slots/{id}/allotments` |
| Selling | `/quotes`, `/carts`, `/carts/{id}/items`, `/carts/{id}/checkout`, `/orders` |
| Tickets | `/orders/{id}/tickets`, `/tickets/{id}/barcode` |
| Gate | `/redemptions`, `/redemptions/batch`, `/slots/{id}/manifest` |
| After sale | `/orders/{id}/refunds`, `/orders/{id}/exchanges`, `/tickets/{id}/void`, `/slots/{id}/cancel` |
| Channels and partners | `/channels`, `/channels/{id}/partner`, `/partners`, `/partners/{id}/credentials`, `/partners/{id}/webhook` |
| Admin | `/users`, `/audit`, `/reports/...`, `/whoami` |
| Provider callback | `/webhooks/payments/{provider}` |

**Conventions**

- Money is an object with a string amount: `{ "amount": "25.00", "currency": "USD" }`.
- Times are ISO 8601 UTC. Enums are sent as names.
- Lists use `?limit=` (maximum 200) and `?cursor=`, returning `nextCursor`.
- Admin updates need `If-Match`: `428` if missing, `412` if stale.
- Business errors are problem details with a stable `code` and a `traceId`. Plain `401` and `403`
  responses from the framework currently have no body.

**Roles:** `OrgAdmin`, `ProductManager`, `BoxOffice`, `Support`, `Finance`, `GateStaff`. Partners
use OAuth client credentials.

`PlatformAdmin` is deliberately none of those. It belongs to whoever runs the deployment, not to any
organization in it, so it cannot be granted through the users endpoint and `OrgAdmin` does not imply
it. It gates `/api/v1/platform/*`, which reads every organization and writes nothing
([ADR 0031](docs/design/adr/0031-the-platform-plane-reads-every-organization-and-writes-none.md)).
Creating an organization is not an endpoint at all and is not going to be: it belongs to a
privileged command
([ADR 0030](docs/design/adr/0030-organizations-are-provisioned-by-the-platform-and-their-people-come-from-their-own-provider.md)),
which is not built yet.

## Background worker

| Job | Default interval | Purpose |
| --- | --- | --- |
| Outbox dispatch | 2 s | Publish events to RabbitMQ |
| Webhook delivery | 2 s | Deliver signed events to partners, with backoff for 24 h |
| Slot cancellation | 10 s | Void and refund a cancelled slot, 100 tickets at a time |
| Hold expiry | 15 s | Return abandoned units to sale |
| Allotment release | 60 s | Return unsold partner units to the shared pool |
| Order reconciler | 60 s | Resolve orders whose payment webhook never arrived |
| Report rollups | 60 s | Rebuild the last 3 days, plus 90 days nightly |
| Reconciliation | 5 min | Retry stuck refunds. Once a day, audit payments and inventory. |
| Idempotency purge | 1 h | Delete keys older than 24 h |

All nine jobs run inside each worker process, each on its own timer. Before every pass a job takes a
database lock, so it never overlaps itself, even with [several workers](#running-more-than-one-worker).

## Event pipeline

Events let other systems react to a sale without slowing it down. The sale itself does **not**
depend on them: holds, payment confirmation and ticket issuing happen directly in the API.

```mermaid
flowchart LR
    A[API or worker<br/>changes data] -->|same transaction| O[(OutboxMessages)]
    O --> J1[OutboxDispatchJob]
    J1 --> X{{RabbitMQ exchange<br/>ticketing.events}}
    X -.-> Q[Your consumers<br/>none exist yet]
    O --> J2[WebhookDeliveryJob<br/>1. fan out]
    J2 --> D[(WebhookDeliveries)]
    D --> J3[WebhookDeliveryJob<br/>2. send]
    J3 --> P[Partner endpoints]
```

Two of the nine jobs process events. They read the same outbox table independently, so a RabbitMQ
problem does not affect partner webhooks.

### 1. Write

The event row is saved in the same transaction as the change it describes. If the change rolls back,
the event never existed.

| Event | Raised when | Sent to partners |
| --- | --- | --- |
| `order.created` | Checkout creates an unpaid order | No |
| `order.confirmed` | Payment succeeds, or the order is free | Yes |
| `order.expired` | The reconciler abandons an unpaid order | No |
| `order.refunded` | Money is returned | Yes |
| `order.refunded_unavailable` | Paid too late and the units were gone | No |
| `ticket.exchanged` | Tickets move to another slot | Yes |
| `ticket.voided` | A ticket is withdrawn | Yes |
| `slot.cancelled` | A slot is called off | Yes |
| `slot.changed` | A slot moves to another time | Yes |

A partner only receives events about its own sales. Slot events go to every partner that sold the slot.

### 2a. Publish to RabbitMQ

Every 2 seconds, `OutboxDispatchJob`:

1. Reads up to 100 undispatched events, oldest first.
2. Publishes them one at a time to the durable topic exchange `ticketing.events`, using the event
   name as the routing key. A consumer can bind to `order.*`, for example.
3. Waits for RabbitMQ to confirm each one, marks it dispatched, and moves to the next.
4. If the batch was full, reads another straight away, so a backlog clears quickly.

**If RabbitMQ is down**, events wait in the table for as long as it takes. The job retries after 2, 4,
8 and 16 seconds, then every 30.

**If RabbitMQ refuses one event**, because it is too large for example, the others are still sent. That
event is skipped for good after 10 refusals, and `ticketing.outbox.abandoned` counts it.

An event can arrive twice. Each message carries the outbox row's ID as its `MessageId`, so consumers
should ignore an ID they have already seen. See
[ADR 0013](docs/design/adr/0013-broker-outages-do-not-use-up-attempts.md).

**There are no RabbitMQ consumers in this repository.** The broker is an integration point for
systems you add later.

### 2b. Deliver partner webhooks

Every 2 seconds, `WebhookDeliveryJob` makes two passes:

1. **Fan out:** takes up to 500 events and writes one delivery row for each partner the event
   concerns that has a webhook URL and is not suspended. A unique index prevents a second copy.
2. **Send:** takes up to 1,000 due deliveries, at most 200 for one partner, and posts up to 100 at
   once, 20 to one partner. Each has a 10-second timeout. Any `2xx` counts as accepted.

It repeats without waiting while batches are full. If a partner does not answer at all, the rest of its
queue waits for the next pass, so it cannot hold up the others.

Failures are retried after 2, 4, 8, 16 and 32 minutes, then hourly. Once a delivery is 24 hours old,
its next failure moves it to a dead-letter state. An admin can list and replay those through
`/partners/{id}/webhook/deliveries`.

Each request carries `X-Event-Id`, `X-Event-Type` and
`X-Signature: t=<timestamp>,v1=<HMAC-SHA256>`, signed over `{timestamp}.{eventId}.{body}`.
Partners should ignore event IDs they have already seen, because a delivery can arrive twice.

### Incoming payment events

Stripe webhooks go to the **API**, not the worker. The API verifies the signature, records the event
in `InboxMessages` (unique on the provider's event ID) and confirms the order within that request.

### Throughput

Each job runs on one worker at a time, so adding workers does not raise these ceilings:

| Path | Default | Ceiling | Setting |
| --- | --- | --- | --- |
| RabbitMQ | 100 at a time, repeated while batches are full | Not measured: one event per broker confirmation and database write | `OutboxDispatch__BatchSize` |
| Webhook fan-out | 500 at a time, repeated while batches are full | 454 events/s | `WebhookDelivery__FanOutBatchSize` |
| Webhook sending | 1,000 at a time, 100 at once | 497 deliveries/s | `WebhookDelivery__DispatchBatchSize`, `__Concurrency`, `__PartnerConcurrency` |

The webhook figures are one run on an 8 GB laptop: 4,000 events to four partners that answered in 50 ms.
Both passes together managed 237 a second. A paid order sends at most one webhook, so that is above the
design target of 200 orders a second. Slower partners lower it, and it has not been measured on
production hardware.
## Databases: local versus scaled

**The application code is the same in both.** The API finds its stores through three connection
strings, so moving from a laptop to a scaled environment is a configuration change:

| Setting | Environment variable |
| --- | --- |
| `ConnectionStrings:Ticketing` | `ConnectionStrings__Ticketing` |
| `ConnectionStrings:Redis` | `ConnectionStrings__Redis` |
| `ConnectionStrings:RabbitMq` | `ConnectionStrings__RabbitMq` |

Environment variables override `appsettings.json`. The API and worker must be given the same values.

### Side by side

| | Local testing | Scaled environment |
| --- | --- | --- |
| **SQL Server** | One Developer-edition container, `sa` login, Docker volume | Managed SQL or an Always On availability group, outside the app's containers |
| **SQL failover** | None | Synchronous standby behind one listener address |
| **SQL login** | `sa` | One least-privilege login for the apps, a separate one for migrations |
| **Encryption** | `Encrypt=False` | `Encrypt=True` with a trusted certificate |
| **Migrations** | `dotnet ef database update` by hand | One pipeline step before each rollout |
| **Redis** | One container | Managed Redis with a replica, TLS and a password |
| **RabbitMQ** | One container | Three-node cluster or managed service, over `amqps` |
| **Keycloak** | `start-dev`, in-memory database | Production mode with its own database, or a managed OIDC provider |
| **API / worker** | 1 / 1, through `dotnet run` | N / 1 or 2 containers |
| **Data loss** | Fine: `docker compose down -v` resets it | Backups with point-in-time restore, and tested restores |

### Local: one small database

`docker compose up -d` starts everything, and the committed `appsettings.json` already points at it.
There is nothing to configure:

```
Server=localhost,1433;Database=Ticketing;User Id=sa;Password=...;TrustServerCertificate=True;Encrypt=False
```

It is a real SQL Server rather than an in-memory stand-in on purpose: row locks and check
constraints are what prevent overselling, so a fake database would not test them. The integration
tests start their own throwaway containers and never touch your development database.

### Scaled: one primary, many API instances

Every API instance connects to the **same primary database**. You do not give each instance its own
database, and you cannot put several writable copies behind a load balancer: the no-oversell
guarantee depends on every hold locking the same row in the same place.

```
ConnectionStrings__Ticketing = Server=tcp:<sql-listener>,1433;Database=Ticketing;User Id=ticketing_app;Password=<secret>;Encrypt=True;MultiSubnetFailover=True;Max Pool Size=50
ConnectionStrings__Redis     = <redis-host>:6380,password=<secret>,ssl=True
ConnectionStrings__RabbitMq  = amqps://<user>:<secret>@<rabbit-host>:5671
```

`MultiSubnetFailover=True` is for an availability group listener. Point the app at a stable name (a
listener or managed endpoint), never at an individual server, so failover needs no app change.

**Budget your connections.** Each process keeps its own pool, and the default maximum is 100:

```
(API instances + workers) x Max Pool Size  <  database connection limit
```

Ten API instances and one worker at the default could open 1,100 connections. At `Max Pool Size=50`
that is 550. Leave room for rolling deployments, when old and new instances overlap. If requests
time out waiting for a connection, look for slow queries before raising the limit.

**Grow the database in this order**, moving on only when measurements say so:

1. **Scale the primary up.** More CPU, memory and faster log storage. This takes you furthest and
   needs no code change.
2. **Add a read replica for reports.** This needs a small code change. There is only one SQL
   connection string today, and report reads share it with everything else. The change is a second,
   read-only connection string (`ApplicationIntent=ReadOnly`) used only by report queries. Holds,
   checkout, redemption and idempotency must stay on the primary, because a replica lags behind it.
3. **Partition `Tickets` and `Redemptions`** by date once they reach tens of millions of rows.
4. **Split by organization or by module.** Every tenant-owned row carries `OrganizationId`, and
   modules talk through interfaces, so both are possible. Neither is built.

**Redis** needs little memory, since every key expires in seconds or minutes. High availability
matters more than size. Persistence is optional because nothing in it is a source of truth.

**RabbitMQ** has no consumer in this repository. If you want to use the events, create a durable
queue bound to `ticketing.events` first: an event published with no queue bound is discarded by the
broker, yet still marked as dispatched.

## Scaling in containers

### Build the images

Both build from the repository root:

```powershell
docker build -f src/Ticketing.Api/Dockerfile -t ticketing-api .
docker build -f src/Ticketing.Worker/Dockerfile -t ticketing-worker .
```

Both run as a non-root user. The API listens on HTTP port 8080. CI builds both images and checks that
the worker starts, but does not push them to a registry.

### What scales, and how

| Component | How to scale | Notes |
| --- | --- | --- |
| **API** | Add instances | No sticky sessions needed. Start with 2 for availability, then scale on CPU and request latency. |
| **Worker** | 1, or 2 for availability | A second one takes over if the first stops. It does not add throughput: tune batch sizes for that. |
| **SQL Server** | Scale up, then add a read replica | Usually the first real limit. |
| **Redis** | Small and highly available | Required once there are 2+ API instances. Without it, each instance counts rate limits separately. |
| **RabbitMQ** | Cluster for availability | Low volume, never in the request path. |

**Adding API instances stops helping when SQL Server is the bottleneck.** One very popular slot is
the clearest case: every hold on it updates the same row, so they queue in the database however many
instances you run. More instances help with total traffic across many slots. The options for a huge
single on-sale (splitting a pool into several rows, a waiting room) are in the design doc but not
built.

### Running more than one worker

Every job takes a SQL Server lock before each pass (`sp_getapplock`). A worker that finds the lock
taken skips that pass and tries again on its next tick. If a worker crashes, SQL Server releases its
locks when the connection closes, so another worker picks the jobs up without any clean-up.

Old and new workers can therefore overlap during a deployment. **The first deployment of this version
is the exception:** the version before it takes no locks, so stop the old worker first that one time.

One limit: if a worker loses its database connection in the middle of a pass, another worker can start
the same job before the first notices. Sales data stays protected by the same SQL rules the API relies
on, but an event or webhook could go out twice. See
[ADR 0012](docs/design/adr/0012-worker-job-locks-in-sql-server.md).

### More than one database

By default everything is in the one database named by `ConnectionStrings:Ticketing`. To spread events over
several, add one setting per extra database, the same in the API and the worker:

```powershell
$env:Shards__two   = "<connection string>"
$env:Shards__three = "<connection string>"

# Order lists and reports read a copy of all of them. Required as soon as there is more than one.
$env:ConnectionStrings__Reporting = "<connection string>"
```

- Migrate every database before starting the API, the reporting database too, by running the migration bundle
  once for each with `ConnectionStrings__Ticketing` pointing at it. Seed only the first.
- Then run this once on every database **except** the reporting one. It makes SQL Server record which rows
  change, which is how the worker knows what to copy:

  ```sql
  EXEC dbo.StartChangeTracking;
  GRANT VIEW CHANGE TRACKING ON SCHEMA::dbo TO [<application user>];
  ```

- Lists and reports answer `503 REPORTING_NOT_READY` until the worker has copied every database once. After that
  they are a few seconds behind. Opening one order is always current.
- New events go to the database with the fewest. Existing events stay in the first one.
- **Never rename or remove a shard that has events.** Its name is stored with them, and requests for those
  events fail until it is back.
- Open carts with the `slotId` they are for. The order is then kept with that event, and an order for one event
  is paid in one transaction. A cart can mix events from different databases, but paying for it, refunding it and
  exchanging its tickets then takes a few steps, which the worker finishes if one is interrupted.
- A refund or exchange that is still being finished answers `409 REFUND_IN_PROGRESS` or `409 EXCHANGE_IN_PROGRESS`.

Databases can also come and go while everything runs. For that, set one pattern in the API and the worker instead
of a setting per database, and `ConnectionStrings:Reporting`:

```powershell
$env:ShardPool__ConnectionPattern = "Server=localhost,1433;Database=Ticketing_{name};User Id=<user>;Password=<password>;TrustServerCertificate=True"
```

The names are in the `Shards` table of the first database
([ADR 0025](docs/design/adr/0025-databases-come-and-go.md)). `Ticketing.Controller` looks after them: it adds databases
before big sales open, evens them out and empties quiet ones
([ADR 0026](docs/design/adr/0026-the-controller-decides-from-the-sales-calendar.md)). It needs an administrator's login:

```powershell
$env:ConnectionStrings__Ticketing = "<first database, administrator>"
$env:ConnectionStrings__Reporting = "<reporting database, administrator>"
$env:ShardPool__ConnectionPattern = "<the pattern, administrator>"
$env:ShardPool__SellerPattern     = "<the pattern the API and the worker use>"
$env:ShardPool__RatedOrdersPerSecond = 400   # what one database can carry; measure it

dotnet run --project src/Ticketing.Controller            # look after the databases
dotnet run --project src/Ticketing.Controller -- list    # show them
```

**It never deletes a database by itself.** A quiet one ends as `Archived`, with a backup that was restored and compared.
Look at it, then allow the deletion by name:

```powershell
dotnet run --project src/Ticketing.Controller -- approve-removal pool1 --by "<your name>"
```

See [ADR 0017](docs/design/adr/0017-ids-name-their-slice-and-events-live-on-shards.md) and
[ADR 0021](docs/design/adr/0021-lists-and-reports-read-a-copy-of-every-shard.md).

### Deployment order

1. **Migrate** the database, as a single job. The runtime images contain no migration tooling, so
   build a migration bundle in your pipeline and run it with the migration login:

   ```powershell
   # Add --target-runtime linux-x64 when the bundle will run on Linux.
   dotnet ef migrations bundle `
     -p src/Ticketing.Infrastructure -s src/Ticketing.Api -o efbundle.exe

   $env:ConnectionStrings__Ticketing = "<connection string for the migration login>"
   .\efbundle.exe
   ```

   Run it from a folder that does not contain `appsettings.json`: next to that file it fails to start,
   because its logging section cannot be loaded there.

   Running it again changes nothing. Do not use `dotnet ef migrations script`: the generated SQL fails
   at `OutboxAudience`, which adds a column and fills it in the same batch.

   The first run against a new database also turns on `READ_COMMITTED_SNAPSHOT`, which briefly
   disconnects other sessions and needs permission to alter the database.
2. **Seed**, first time only: run the API image with `--seed`. It creates the organization and exits.
   `Seed__OrganizationId` must match the `org_id` claim in your tokens, or every query returns
   nothing.
3. **Roll out the API.** Keep migrations backward compatible, because old and new instances run
   together.
4. **Roll out the worker.** Overlap is fine, except [the first time](#running-more-than-one-worker).

### Mapping to Kubernetes

Only the outline, as a starting point:

| This service | Kubernetes |
| --- | --- |
| API | Deployment + Service + Ingress (TLS here), with an autoscaler from 2 replicas |
| Worker | Deployment with 1 or 2 replicas, no autoscaler |
| Migrations, seeding | Jobs, run before the rollout |
| Connection strings, keys | Secrets, exposed as environment variables |
| Liveness probe | `/health/live`: process only, never checks dependencies |
| Readiness probe | `/health/ready`: fails only when SQL is unreachable. Redis and RabbitMQ are reported but do not fail it. |
| SQL Server, Redis, RabbitMQ | Preferably managed services outside the cluster |

The worker has no HTTP endpoint, so it cannot use HTTP probes. Watch its backlog metrics instead.

## Configuration reference

Use `__` in place of `:` in environment variables. Never commit real secrets: use
`dotnet user-secrets` locally and your platform's secret store elsewhere.

| Setting | Needed by | Notes |
| --- | --- | --- |
| `ConnectionStrings__Ticketing` / `__Redis` / `__RabbitMq` | Both | See [above](#databases-local-versus-scaled) |
| `Signing__MasterKey` | Both | **Required**, at least 32 characters. Same value everywhere. It encrypts the barcode signing keys and webhook secrets, so back it up: losing it makes them unreadable. |
| `Authentication__Authority` | API | OIDC issuer URL. Must exactly match the `iss` claim. |
| `Authentication__Audience` | API | Default `ticketing-api` |
| `Authentication__RequireHttpsMetadata` | API | **Set to `true` in production.** The committed default is `false`, and the API refuses to start that way outside Development. |
| `Payments__Provider` | Both | `stripe`. **Anything else silently uses the in-memory fake.** |
| `Payments__Stripe__SecretKey`, `Payments__Stripe__WebhookSecret` | Both | Required with Stripe |
| `Keycloak__Enabled` | API | `true` to create real partner credentials. Otherwise a fake is used. |
| `Keycloak__BaseUrl`, `__Realm`, `__AdminClientId`, `__AdminClientSecret` | API | Used when enabled |
| `Tax__Rates__<jurisdiction>` | API | Tax percentage per jurisdiction |
| `RateLimiting__...` | API | Policies and partner tiers |
| `TrustedProxies__Networks__0`, `TrustedProxies__Addresses__0` | API | Your ingress, as a CIDR range or an address. Only then is `X-Forwarded-For` believed. `TrustedProxies__Hops` if there is more than one. |
| `AvailabilityCache__TtlMilliseconds` | API | Default 2 seconds |
| `Otlp__Endpoint` | Both | Turns on telemetry export |
| `Seed__...` | API, with `--seed` | Organization and venue to create |
| `BrowserClients__AllowedOrigins__0` | API | Each interface's origin, in full. A wildcard, a path or a trailing slash fails at startup, because `WithOrigins` accepts all three and then matches nothing. Empty means no browser may call the API, which is right for a deployment serving only partners. |
| `Api__BaseAddress`, `Oidc__Authority`, `Oidc__ClientId` | Organization interface | In `wwwroot/appsettings.json`, because a WebAssembly client's configuration is downloaded with it. Nothing secret belongs there — a public client holds no secret, which is why it uses PKCE. |
| `Store__ApiBaseAddress`, `Store__Authority`, `Store__ClientId` | Storefront | Where the API is, and the channel it sells as |
| `Store__ClientSecret` | Storefront | **Required**, and never in a file. The storefront sells on a channel's behalf, so this is a selling credential; the host refuses to start without it. |

Worker intervals and batch sizes are configurable per job, for example
`HoldExpiry__IntervalSeconds` or `OutboxDispatch__BatchSize`.

## Before you scale: known gaps

Found by reading the code, and not yet reproduced by a test.

1. **Proxies must be configured.** Until your ingress is listed under `TrustedProxies`, all callers
   without a token share one rate-limit window.
2. **The 500 orders/s burst does not reliably meet its target.** With 2 API instances and a new database,
   nearly every order is served, but p95 was between 204 and 1,270 ms in three runs. The target is 300. This
   is accepted as the limit of the test hardware. It gets much slower once the database outgrows SQL
   Server's memory. See
   [the results](tests/load/README.md#results).
3. **`/openapi/v1.json` is public in every environment.** `/docs` is available only in Development
   and Testing.

Functional gaps are tracked in [docs/progress.md](docs/progress.md).

## Observability

- **Logs:** to stdout. The API writes structured JSON with a correlation ID. The worker uses the
  default .NET console format.
- **Traces and metrics:** OpenTelemetry over OTLP, off until `Otlp__Endpoint` is set.
- **Watch these first:** `ticketing.outbox.lag`, `ticketing.outbox.abandoned`, `ticketing.holds.expiry_lag`,
  `ticketing.webhooks.pending` and `ticketing.reconciliation.open_findings`. Rising lag means the
  worker is stopped or falling behind.

The full metric list and suggested alerts are in
[docs/design/observability.md](docs/design/observability.md).

## Testing and CI

```powershell
dotnet test tests/Ticketing.UnitTests   # fast, no Docker
dotnet test                             # everything; Docker must be running
dotnet format --verify-no-changes
dotnet build -warnaserror
```

Integration tests use real containers. They include 1,000 parallel holds on a 100-unit slot (exactly
100 succeed) and 1,000 parallel scans of one ticket (exactly one is admitted).

GitHub Actions checks vulnerable packages, formatting, build warnings, unit tests, OpenAPI drift, the
integration tests in four parallel shards, and both image builds.

Load tests are run by hand: see [tests/load/README.md](tests/load/README.md).

## Further reading

| Document | Contents |
| --- | --- |
| [docs/design/phase1.md](docs/design/phase1.md) | Full technical design |
| [docs/design/phase2-scale-out.md](docs/design/phase2-scale-out.md) | Proposed design for 10,000 orders/s: Kubernetes and automatic database shards |
| [docs/design/adr/](docs/design/adr/) | Architecture decisions and their reasons |
| [docs/progress.md](docs/progress.md) | Current state and open work |
| [docker/README.md](docker/README.md) | Local stack, tokens and test users |
| [CLAUDE.md](CLAUDE.md) | Conventions and rules for contributing |
