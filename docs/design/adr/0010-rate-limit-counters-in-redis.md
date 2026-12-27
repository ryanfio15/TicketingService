# 0010. Rate-limit counters in Redis, behind the built-in limiter

- Status: accepted
- Date: 2026-12-22
- Amended: 2026-12-27: the `reports` and `X-Forwarded-For` shortfalls are closed, and people are
  counted separately. See the end.
- Deciders: maintainer

## Context

Spec section 5 specifies six rate-limit policies, and two sentences that pull in different
directions:

> Limits are partitioned by `client_id` (or by IP for unauthenticated calls) using the built-in
> ASP.NET Core rate limiter. Counters live in Redis, so a client's limit holds across every API
> instance.

ASP.NET Core's rate limiter keeps its counters in process memory. There is no shared-state option
in the framework, so "the built-in limiter" and "counters in Redis" cannot both be taken literally
without supplying the missing half.

Shared counters are not a nicety here. Spec section 1 targets two to four API instances; with
in-process counters a `read` policy of 600/min becomes 2,400/min across four instances, and the
`checkout` policy of 30/min becomes 120. A limit that changes when you scale is not a limit.

Three options were considered:

1. **Take a package.** `cristipufu/aspnetcore-redis-rate-limiting` (MIT) implements token bucket,
   sliding window and concurrency limiters on Redis against the framework's own abstractions.
2. **Write the counter, keep the framework.** Implement `RateLimiter` over a port whose Redis
   implementation holds the counter.
3. **Ship in-process and accept the gap.** Record that limits are per instance.

## Decision

Option 2, at the maintainer's direction.

`StoreBackedRateLimiter` implements the framework's `RateLimiter` and delegates its decision to
`IRateLimitStore`. The framework keeps its partitioning, its middleware, its metrics and its
`[EnableRateLimiting]` attributes; only the counter moves. Two implementations exist:
`RedisRateLimitStore` for any deployment with Redis, and `InProcessRateLimitStore` for one without,
which is honest about being per-instance rather than pretending otherwise.

The Redis counter is a **fixed window** advanced by one Lua script, so the increment and the limit
check are a single atomic step — the same reasoning invariant 1 applies to inventory. A refused
request still increments, so a client hammering a spent window keeps it spent.

## Why not the package

It would have been less code and is a reasonable library. The decision against it is narrow: this
is code on the request path of every endpoint, the behaviour needed is about forty lines, and a
third-party limiter sits between a caller and every route in the system. The project already holds
a line about dependencies on hot paths — inventory, redemption and availability are hand-written
SQL for the same reason.

Revisit if concurrency limiting is needed (see below), where the package's implementation is
substantially more work to reproduce than its window limiters.

## What is not the spec's table

Three deviations, each because the spec's wording and a fixed-window counter do not align. They
are listed here rather than only in code comments, because a reader comparing the implementation
to section 5 will otherwise think they have found a bug.

- **`redeem` is 50 permits per second**, not "20/s, burst 50". A fixed window cannot express a
  sustained rate and a separate burst allowance; a one-second window of 50 gives a gate rush its
  burst and caps the sustained rate at 50/s rather than 20/s. The looser of the two numbers was
  chosen because refusing a scan at a gate puts a person in a doorway.
- **`reports` applies a rate where the spec asks for 2 concurrent requests.** This is the real
  shortfall. A concurrency limit needs a lease held for the request's lifetime and released on
  completion *including* on client disconnect, which is a different shape from a counter. The
  protection being bought — that one client cannot have many expensive queries running at once —
  is only partly delivered: a client may now start a hundred sequential report requests a minute
  apart. **Outstanding.**
- **`X-Forwarded-For` is not consulted**, so the `anonymous` policy partitions on the connection
  address. Behind the reverse proxy section 5 assumes, every anonymous request arrives from the
  proxy's address and therefore shares one window. Reading the header unconditionally would be
  worse: any anonymous caller could choose their own partition by setting it, defeating the limit
  entirely. The fix is `ForwardedHeaders` configured with the known proxy, which depends on the
  hosting decision. **Outstanding.**

## Consequences

- **A tier change takes up to a minute to apply.** The per-channel rate-limit tier is a database
  read and the limiter runs before everything else, so it is cached for 60 seconds — the same
  window spec section 13 gives the disabled-user check. If immediacy is ever needed, the answer is
  an eviction hook on the channel update, not a shorter TTL.
- **The limiter fails open.** A Redis fault allows the request and logs it. A limiter that failed
  closed would turn a cache blip into a total outage, and section 5 already puts volumetric
  defence at the reverse proxy, so what is lost is fairness between legitimate clients for the
  duration.
- **A client can spend its allowance twice across a window boundary.** The familiar fixed-window
  cost. A sliding window needs a sorted set per client and a member per request to buy fairness at
  a boundary a client cannot observe.
- **The synchronous acquire path always reports failure.** The counter is a network hop away and
  blocking on it would put Redis on the request thread, which CLAUDE.md forbids. This is only
  correct while ASP.NET Core's middleware falls through to the asynchronous path, so
  `RateLimitingTests.Allowed_RequestsAreNotRejected` asserts the fall-through rather than trusting
  it: if a framework version ever stopped, every request would be refused, which is too total a
  failure to leave resting on an assumption about someone else's code.

## Amendment, 2026-12-27

- **`reports` is now 2 at once.** Each request takes a place in a Redis sorted set and gives it back
  when it ends, including when the client disconnects. A place that is never given back, because the
  instance died, frees itself after two minutes. This was about thirty lines, so the package is still
  not needed.
- **`X-Forwarded-For` is believed only from proxies listed under `TrustedProxies`.** None are by
  default.
- **People are counted by subject and apps by `client_id`.** The limiter used to prefer `azp`, which
  Keycloak also puts on a person's token to name the app they signed in with. Everybody using the web
  store or the staff console therefore shared one allowance. Only a service account's token has
  `client_id`; this was checked against Keycloak 26.4, and `KeycloakCredentialTests` keeps checking it.
