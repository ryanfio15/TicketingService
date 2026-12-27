# 0013. A broker outage delays events and never drops them

- Status: accepted
- Date: 2026-12-26
- Deciders: maintainer

## Context

The outbox exists so that an event is never lost. Two faults in the dispatcher broke that:

- Every failed publish counted against the oldest event, and an event is skipped after 10 failures.
  With the broker down, that abandoned about one healthy event every 20 seconds.
- Publishing did not wait for the broker to confirm. A publish succeeded once its bytes reached the
  local socket, so an event could be marked dispatched that the broker never received.

Both were reproduced with real containers. Out of 30 events queued around one outage, 11 were lost.

## Decision

**Wait for confirmation.** The channel uses publisher confirms, and a publish that is not confirmed
within 10 seconds has failed.

**Ask whose fault a failure is.** The publisher answers `Accepted`, `Unavailable` or `Rejected`.

- `Unavailable` is everything that would stop any event: no connection, no confirmation in time, a
  refused login, a missing exchange, or a broker that answers "no" because it is overloaded or a queue
  is full. The event is not touched, and the dispatcher tries again after 2, 4, 8 and 16 seconds, then
  every 30, for as long as it takes.
- `Rejected` is a refusal of one message, in practice one over the broker's size limit. It uses one of
  that event's 10 attempts, and the events behind it are still sent.

A failure we cannot place counts as `Unavailable`. Being wrong that way holds events up and raises the
lag alert; being wrong the other way loses them silently.

**Send the outbox row's ID as the message ID**, the same on every retry.

**Clear a backlog without waiting for the timer.** While batches come back full, the next is read
straight away.

**Save a batch once** (added 2026-12-27). The results of a batch of up to 100 events are written together
after the last one is confirmed, instead of one write per event. Whatever was confirmed is still saved
when the broker fails or the worker is stopped part way.

## Consequences

- Delivery is still at least once. A confirmation that arrives too late sends an event twice, and a
  crash before the database write sends up to a whole batch twice. Consumers should ignore a message ID they
  have already seen.
- A permanent broker fault, such as a wrong password, now stops all events instead of discarding them.
  `ticketing.outbox.lag` rises until someone fixes it.
- After the broker returns, it can take up to 30 seconds before sending resumes.
- Confirmation does not mean anyone received the event. RabbitMQ confirms and discards an event when
  no queue is bound to the exchange.
- Events abandoned before this change stay abandoned. Nothing replays them.
