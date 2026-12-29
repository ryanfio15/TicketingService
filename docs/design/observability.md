# Observability: metrics, traces and alerts

Spec §13's observability requirements, as built. The alert expressions below are
written for Azure Monitor, the hosting target when they were made. Phase 1 has since moved to the
FABRIC testbed (2026-12-27), where no alerts are set up. The metrics themselves are plain OpenTelemetry and carry over unchanged to anything
else.

## How telemetry leaves the process

Both hosts export over **OTLP** and nothing else. For Azure that means either the OpenTelemetry
Collector with its Azure Monitor exporter, or Application Insights' own OTLP ingestion endpoint.

`Azure.Monitor.OpenTelemetry.AspNetCore` would remove one hop and attach Application Insights'
own correlation conventions. It is **not** referenced: it is a new package, and CLAUDE.md says to
ask before adding one. Worth asking for before the first production deployment, not during it.

Export is off unless `Otlp:Endpoint` is configured. A host with no collector must not spend
request budget retrying connections to localhost. The instrumentation is registered either way, so
the code path is identical in every environment — environment-dependent code paths are the shape
of defect [ADR 0007](adr/0007-tests-may-substitute-dependencies-not-host-configuration.md) exists
to prevent.

## Business metrics (§13)

Recorded through `TicketingMetrics`, on the `Ticketing` meter. Built on `System.Diagnostics.Metrics`
from the base class library, so the Application layer takes no vendor dependency.

| Metric | Type | Tags | Answers |
| --- | --- | --- | --- |
| `ticketing.holds.placed` | counter | — | Holds that took inventory |
| `ticketing.holds.refused` | counter | `reason` | Refusals, by cause |
| `ticketing.orders.confirmed` | counter | — | Orders that issued admissions |
| `ticketing.payments.failed` | counter | `reason` | Declines and provider refusals |
| `ticketing.refunds` | counter | `outcome` | Refunds and how they ended |
| `ticketing.redemptions` | counter | `result` | Every scan, including refusals |
| `ticketing.webhooks.deliveries` | counter | `outcome` | Delivery attempts |

**The sold-out rate** spec §13 asks for is derived, not stored:
`holds.refused{reason="insufficient"} / (holds.placed + holds.refused{reason="insufficient"})`.
It is a ratio of two counters rather than its own metric because a stored ratio cannot be
re-aggregated across instances or time windows.

**Tag cardinality is deliberately low.** Adding `organization_id` to every counter is the obvious
next step and the wrong one: it multiplies every series by the tenant count, which is how both a
metrics bill and a dashboard become unusable. Per-tenant figures are a reporting question, and
§12.7's reports answer it from the database.

Redemption counts exclude dry runs. A dry run is a device asking a question, not somebody at a
gate, and counting it would inflate exactly the number a venue uses to judge attendance.

## System metrics (§13)

Request latency by endpoint comes from `AddAspNetCoreInstrumentation`, as a **histogram**. The
p50/p95/p99 the spec asks for are computed by the backend from that histogram, not in process:
percentiles cannot be averaged across instances, so pre-aggregating them would produce numbers
that are wrong the moment there are two.

The backlog gauges are the worker's, on the `Ticketing.Worker` meter, because only the process
that drains a queue can honestly say whether it is keeping up:

| Metric | Unit | Answers |
| --- | --- | --- |
| `ticketing.outbox.lag` | seconds | Age of the oldest undispatched event |
| `ticketing.outbox.abandoned` | events | Refused by the broker 10 times and no longer tried |
| `ticketing.holds.expiry_lag` | seconds | How overdue the most overdue hold is |
| `ticketing.webhooks.pending` | deliveries | Attempts waiting |
| `ticketing.webhooks.dead_lettered` | deliveries | Needing an admin |
| `ticketing.reconciliation.open_findings` | findings | Unresolved discrepancies |
| `ticketing.reporting.lag` | seconds | How far behind order lists and reports are |

Each gauge answers zero when it cannot read the database rather than throwing. A callback that
threw would take the whole collection cycle with it and lose the business counters too — and a
backlog gauge vanishing during an outage is the moment somebody most needs the rest of the
numbers.

**Not covered:** queue depth at RabbitMQ and SQL connection-pool use. The first needs the broker's
own management metrics rather than anything this process can see; the second needs
`OpenTelemetry.Instrumentation.Runtime`, which is not among the pinned packages. Both are recorded
as outstanding in `docs/progress.md` rather than approximated with a number that would read as
authoritative.

## Alerts (§13)

Azure Monitor alert rules. Each has a stated reason, because an alert nobody can act on gets muted
and then everything gets muted with it.

### 5xx rate above 1%

```kusto
requests
| where timestamp > ago(5m)
| summarize failures = countif(toint(resultCode) >= 500), total = count()
| extend rate = todouble(failures) / total
| where total > 20 and rate > 0.01
```

The `total > 20` guard matters: on a quiet night one 500 out of three requests is 33% and means
nothing. Without it the alert fires every time traffic is low, which is how a real alert gets
ignored.

### Outbox lag above 30 seconds

Threshold on `ticketing.outbox.lag`, average over 5 minutes, greater than 30.

Lag is the symptom that covers every cause — broker down, worker not running, a poison message
blocking a batch — and it is what a partner experiences. Alerting on "the worker is not running"
instead would miss the case where it is running and failing.

### Any abandoned event

Threshold on `ticketing.outbox.abandoned`, greater than 0.

Each one is an event a subscriber will never get from the broker. An outage does not cause them
(ADR 0013), so this means a message the broker will not take, and the row's `LastError` says why. An
abandoned event also holds `ticketing.outbox.lag` up, because it is never dispatched.

### Any inventory drift

Threshold on `ticketing.reconciliation.open_findings` where the finding kind is `InventoryDrift`,
greater than 0, with no tolerance.

Zero tolerance because drift is **always a bug**: a pool's counter and its admissions are written
in the same transaction, so a difference means some path bypassed one of them. There is no
"acceptable amount" of it, which is why this is the one alert with no threshold to tune.

### Reconciliation exceptions

Threshold on `ticketing.reconciliation.open_findings`, greater than 0, evaluated daily rather than
continuously — the checks that produce them run daily, so a tighter window would just re-alert on
the same findings.

A finding's `occurrenceCount` climbing day after day is the signal that nobody is dealing with it.
That is visible in the report rather than in the alert, deliberately: an alert should say
something is wrong, and the list should say how long it has been wrong.

### Lists and reports falling behind

Threshold on `ticketing.reporting.lag`, greater than 60 seconds for five minutes, for each shard.

The copy runs every two seconds, so a minute means it fails or cannot keep up, and people are looking at old
lists without knowing it (ADR 0021). A shard that was never copied reports 0 here: then lists and reports
answer 503, which shows up as server errors.

### Payment failure spike

```kusto
customMetrics
| where name == "ticketing.payments.failed"
| summarize failures = sum(value) by bin(timestamp, 5m)
| where failures > 10
```

A rate, not a count, because some declines are normal and a venue selling thousands of tickets an
hour will always have some. The number worth waking somebody for is a *change* — usually a
provider incident or a misconfigured key, both of which show up as a step change rather than a
drift.

## Traces

`AddAspNetCoreInstrumentation`, `AddHttpClientInstrumentation` and `AddSqlClientInstrumentation`
in both hosts. The SQL instrumentation is what makes a slow endpoint attributable to a statement
rather than to a guess.

Health probes are filtered out of traces. The load balancer calls them every few seconds forever,
and they would otherwise dominate the volume while telling nobody anything.

The correlation id from `CorrelationIdMiddleware` is already on every log line (M1); OpenTelemetry
adds the trace and span ids alongside it, so a log line found in Application Insights links to the
trace it came from.
