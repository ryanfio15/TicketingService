// Orders at a steady rate while the shard controller adds databases and moves events between them (ADR 0026).
//
// While an event moves, new requests for it wait, and the few that were already running get 503 with Retry-After.
// Buyers here do what a real client does: they send the same request again, with the same idempotency key. The
// number of accepted orders at the end has to be the number of orders in the databases. How long each move made
// buyers wait is in SliceMoves.PausedMilliseconds.
//
// RATE is orders per second and DUR how long. SLOT_ID and TICKET_TYPE_ID are as in order-commit.js.

import http from 'k6/http';
import { sleep } from 'k6';
import { Counter, Trend } from 'k6/metrics';
import { BASE_URL, SLOT_ID, TICKET_TYPE_ID, authHeaders, idempotencyKey, requireFixtures } from './lib/config.js';

const accepted = new Counter('orders_accepted');
const failed = new Counter('orders_failed');
const retried = new Counter('orders_retried');
const duration = new Trend('order_duration', true);

const rate = Number(__ENV.RATE || 200);

export const options = {
  scenarios: {
    steady: {
      executor: 'constant-arrival-rate',
      rate,
      timeUnit: '1s',
      duration: __ENV.DUR || '5m',
      preAllocatedVUs: Math.min(rate * 2, 2000),
      maxVUs: 6000,
    },
  },
  thresholds: {
    order_duration: ['p(95)<300'],
    orders_failed: ['count<1'],
  },
};

const SLOT_IDS = SLOT_ID.split(',');
const TICKET_TYPE_IDS = TICKET_TYPE_ID.split(',');

export function setup() {
  requireFixtures([
    { name: 'SLOT_ID', value: SLOT_ID },
    { name: 'TICKET_TYPE_ID', value: TICKET_TYPE_ID },
  ]);
}

// Sends one request until the event has moved. Gives up after 15 seconds.
function send(name, path, body, state) {
  const params = { headers: authHeaders({ 'Idempotency-Key': `${idempotencyKey()}-${name}` }), tags: { name } };
  const first = Date.now();
  let response = http.post(`${BASE_URL}${path}`, body, params);

  while (response.status === 503 && Date.now() - first < 15000) {
    sleep(0.25);
    response = http.post(`${BASE_URL}${path}`, body, params);
    state.retried = true;
  }

  return response;
}

function fail(step, response) {
  failed.add(1, { step, status: String(response.status) });
  console.error(`${step} ${response.status} ${String(response.body).slice(0, 300)}`);
}

export default function () {
  const index = Math.floor(Math.random() * SLOT_IDS.length);
  const slotId = SLOT_IDS[index];
  const ticketTypeId = TICKET_TYPE_IDS[TICKET_TYPE_IDS.length === 1 ? 0 : index];
  const state = { retried: false };
  const started = Date.now();

  const cart = send('cart', '/api/v1/carts', JSON.stringify({ slotId }), state);

  if (cart.status !== 201) {
    fail('cart', cart);

    return;
  }

  const cartPath = `/api/v1/carts/${cart.json().id}`;
  const hold = send('hold', `${cartPath}/items`, JSON.stringify({ slotId, ticketTypeId, quantity: 1 }), state);

  if (hold.status !== 200) {
    fail('hold', hold);

    return;
  }

  const checkout = send('checkout', `${cartPath}/checkout`, null, state);

  if (checkout.status !== 202) {
    fail('checkout', checkout);

    return;
  }

  accepted.add(1);
  duration.add(Date.now() - started);

  if (state.retried) {
    retried.add(1);
  }
}
