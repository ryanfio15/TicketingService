# 0011. Readiness fails only when SQL Server is unreachable

- Status: accepted
- Date: 2026-12-26
- Deciders: maintainer

## Context

Spec section 13 defined `/health/ready` as "SQL, Redis and RabbitMQ reachable", and a failure of any
one answered 503.

The API does not need all three. Availability falls back to SQL when Redis is down, rate limits fail
open (ADR 0010), and the API never publishes to RabbitMQ: events wait in the outbox for the worker.

Every instance shares the same Redis and the same broker, so they all fail the probe together. A load
balancer would then have no instance left, and an outage of something the API can do without would
stop sales entirely.

## Decision

SQL Server stays `Unhealthy` on failure (503). Redis and RabbitMQ become `Degraded`, which answers
200 and is still named in the response body.

Commands to a disconnected Redis now fail at once (`BacklogPolicy.FailFast`). By default they wait
out the five-second timeout first, so an instance kept in rotation would have been too slow to be
worth keeping.

## Consequences

- A Redis or RabbitMQ outage no longer removes instances from rotation. **It also no longer shows up
  as a failing probe**, so alert on the `Degraded` status or on the dependencies themselves.
- While Redis is down, rate limits are not enforced. That was already the behaviour; instances now
  stay in service while it is true.
- Commands issued during a brief Redis reconnect fail instead of waiting. Both callers treat that as
  a cache miss or an allowed request.
