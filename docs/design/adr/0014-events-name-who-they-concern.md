# 0014. Events name who they concern

- Status: accepted
- Date: 2026-12-27
- Deciders: maintainer

## Context

Webhook fan-out sent every event to every partner in the organization. A reseller received its
competitors' orders and the organization's direct sales. Spec section 8 says partners hear about
their own.

An outbox row held only an organization and a JSON payload, so fan-out could not tell whose sale an
event was about.

## Decision

Each outbox row says who it concerns, set by the code that queues it:

- **One channel**, for anything about an order or its tickets. It goes to that channel's partner.
- **The sellers of a slot**, for `slot.changed` and `slot.cancelled`. It goes to each partner whose
  channel has ever had a paid order for the slot, including orders refunded since.
- **Nobody**, when neither is set. A direct sale has no channel, so it goes to nobody.

`IOutbox.Queue` requires the audience, so new code cannot forget to choose. A mistake means a missing
webhook rather than somebody else's data.

## Alternatives

- **Read the order ID from the payload during fan-out.** No schema change, but privacy would then
  depend on the shape of a JSON string.
- **Work out a slot's sellers when the event is queued.** It would lock in the answer inside the
  transaction, but adds a query to the request and a row per seller.

## Consequences

- Two nullable columns on `OutboxMessages`. The migration fills them in for events not yet fanned out.
- Deliveries created before the upgrade keep their addressee, including wrong ones. Before upgrading a
  live system, delete the pending rows in `WebhookDeliveries` that belong to other partners' sales.
- A partner with no channel receives nothing.
