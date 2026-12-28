// Spec section 1: availability reads at 2,000 requests/s sustained, p95 under 50 ms when cached.
//
// The cached qualifier is the whole design of this test. Spec section 13 caches availability in
// Redis for 2 seconds and evicts it on every inventory change, so a run that only ever reads
// cannot measure the real thing: it would warm the cache once and then report Redis latency for
// twenty minutes. The scenarios below therefore run a small, continuous stream of holds against
// the same slot, which evicts the key and forces real cache misses into the read path at roughly
// the rate production would see.

import http from 'k6/http';
import { check } from 'k6';
import { Rate } from 'k6/metrics';
import { BASE_URL, SLOT_ID, TICKET_TYPE_ID, authHeaders, idempotencyKey, requireFixtures } from './lib/config.js';

const staleReads = new Rate('availability_stale_reads');

export const options = {
  scenarios: {
    // The measured load: a constant arrival rate, not a constant number of virtual users.
    // Arrival rate is what the target is expressed in, and with fixed VUs a slow response
    // reduces the offered load, so the system would appear to keep up with whatever it could
    // manage rather than with 2,000/s.
    reads: {
      executor: 'constant-arrival-rate',
      rate: 2000,
      timeUnit: '1s',
      duration: '5m',
      preAllocatedVUs: 200,
      maxVUs: 1000,
      exec: 'readAvailability',
    },

    // Enough write traffic to keep evicting the cache key.
    evictions: {
      executor: 'constant-arrival-rate',
      rate: 5,
      timeUnit: '1s',
      duration: '5m',
      preAllocatedVUs: 10,
      maxVUs: 50,
      exec: 'placeHold',
    },
  },
  thresholds: {
    // Scoped to the read scenario. A combined p95 would be dragged by the hold path, which has a
    // different target and would mask a read regression behind a fast write.
    'http_req_duration{scenario:reads}': ['p(95)<50'],
    'http_req_failed{scenario:reads}': ['rate<0.001'],
  },
};

export function setup() {
  requireFixtures([
    { name: 'SLOT_ID', value: SLOT_ID },
    { name: 'TICKET_TYPE_ID', value: TICKET_TYPE_ID },
  ]);
}

export function readAvailability() {
  const response = http.get(
    `${BASE_URL}/api/v1/slots/${SLOT_ID}/availability`,
    { headers: authHeaders(), tags: { name: 'availability' } },
  );

  check(response, {
    'availability is 200': (r) => r.status === 200,
  });

  // A negative remaining count would mean the cache served something impossible. Tracked rather
  // than asserted per-request so one bad read does not stop the run, but a non-zero rate here is
  // a correctness failure and not a performance one.
  if (response.status === 200) {
    const body = response.json();
    staleReads.add(body !== null && body.remaining < 0);
  }
}

export function placeHold() {
  const cart = http.post(
    `${BASE_URL}/api/v1/carts`,
    JSON.stringify({ slotId: SLOT_ID }),
    { headers: authHeaders({ 'Idempotency-Key': idempotencyKey() }), tags: { name: 'cart' } },
  );

  if (cart.status !== 201) {
    return;
  }

  http.post(
    `${BASE_URL}/api/v1/carts/${cart.json().id}/items`,
    JSON.stringify({ slotId: SLOT_ID, ticketTypeId: TICKET_TYPE_ID, quantity: 1 }),
    { headers: authHeaders({ 'Idempotency-Key': idempotencyKey() }), tags: { name: 'hold' } },
  );
}
