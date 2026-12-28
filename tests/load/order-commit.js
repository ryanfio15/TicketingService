// Spec section 1: 200 order commits/s sustained with a 500/s burst, p95 under 300 ms excluding
// the payment provider.
//
// "Excluding the payment provider" is why this stops at checkout. Checkout commits the order and
// creates the payment intent; everything after that is the provider's latency and the webhook
// round trip, and including it would report somebody else's speed as this system's. The intent
// creation itself is kept in, because a deployment cannot opt out of it.

import http from 'k6/http';
import { check } from 'k6';
import { Trend, Counter } from 'k6/metrics';
import { BASE_URL, SLOT_ID, TICKET_TYPE_ID, authHeaders, idempotencyKey, requireFixtures } from './lib/config.js';

// Measured separately from http_req_duration because a commit is three requests, and the target
// is about the commit as a buyer experiences it rather than about any one call.
const commitDuration = new Trend('order_commit_duration', true);
const soldOut = new Counter('order_commit_sold_out');

export const options = {
  scenarios: {
    sustained: {
      executor: 'constant-arrival-rate',
      rate: 200,
      timeUnit: '1s',
      duration: '5m',
      preAllocatedVUs: 300,
      maxVUs: 1500,
    },

    // The burst, started after the sustained phase has settled. Separate rather than a ramp so
    // the two numbers in the target can be read off independently: a ramp gives one blended
    // figure and the spec asks for two.
    burst: {
      executor: 'constant-arrival-rate',
      rate: 500,
      timeUnit: '1s',
      duration: '1m',
      startTime: '5m',
      preAllocatedVUs: 600,
      maxVUs: 2000,
    },
  },
  thresholds: {
    // One per phase, so a slow burst does not hide whether the sustained rate was met.
    'order_commit_duration{scenario:sustained}': ['p(95)<300'],
    'order_commit_duration{scenario:burst}': ['p(95)<300'],
    dropped_iterations: ['count<100'],

    // Sold-out responses are not failures: the slot has finite inventory and a load test that ran
    // long enough will exhaust it. They are counted so a run can be discarded if the fixture was
    // too small, which otherwise shows up as a fast, meaningless pass.
    'http_req_failed{name:checkout}': ['rate<0.01'],
  },
};

export function setup() {
  requireFixtures([
    { name: 'SLOT_ID', value: SLOT_ID },
    { name: 'TICKET_TYPE_ID', value: TICKET_TYPE_ID },
  ]);
}

// One slot, or several separated by commas. Every hold on a slot updates the same inventory row, so
// one slot measures the hottest possible event and several measure the system as a whole.
// The ticket types are matched to the slots in order; one alone is used for every slot.
const SLOT_IDS = SLOT_ID.split(',');
const TICKET_TYPE_IDS = TICKET_TYPE_ID.split(',');

export default function () {
  const index = Math.floor(Math.random() * SLOT_IDS.length);
  const slotId = SLOT_IDS[index];
  const ticketTypeId = TICKET_TYPE_IDS[TICKET_TYPE_IDS.length === 1 ? 0 : index];
  const started = Date.now();

  const cart = http.post(
    `${BASE_URL}/api/v1/carts`,
    JSON.stringify({ slotId }),
    { headers: authHeaders({ 'Idempotency-Key': idempotencyKey() }), tags: { name: 'cart' } },
  );

  if (!check(cart, { 'cart created': (r) => r.status === 201 })) {
    return;
  }

  const cartId = cart.json().id;

  const item = http.post(
    `${BASE_URL}/api/v1/carts/${cartId}/items`,
    JSON.stringify({ slotId, ticketTypeId, quantity: 1 }),
    { headers: authHeaders({ 'Idempotency-Key': idempotencyKey() }), tags: { name: 'hold' } },
  );

  if (item.status === 409) {
    soldOut.add(1);

    return;
  }

  if (!check(item, { 'hold placed': (r) => r.status === 200 })) {
    return;
  }

  const checkout = http.post(
    `${BASE_URL}/api/v1/carts/${cartId}/checkout`,
    null,
    { headers: authHeaders({ 'Idempotency-Key': idempotencyKey() }), tags: { name: 'checkout' } },
  );

  if (check(checkout, { 'checkout accepted': (r) => r.status === 202 })) {
    commitDuration.add(Date.now() - started);
  }
}
