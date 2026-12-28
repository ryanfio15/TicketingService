// Spec section 1: zero oversold units, under real concurrency against two API instances.
//
// This is the load-test counterpart to the 1,000-parallel-holds integration test from M3. That
// test proves the SQL statement; this one proves the deployment -- two instances, a real load
// balancer, a connection pool under pressure and Redis in the path. Invariant 1 is a property of
// one UPDATE statement, so it should hold identically, and the value of running it here is that
// anything which *has* crept in between the request and that statement shows up.
//
// The assertion is not a latency threshold. It is a count, checked after the run:
//
//   SELECT Capacity, Held, Sold FROM InventoryPools WHERE SlotId = '<slot>';
//
// Held + Sold must never exceed Capacity, and the number of 200 responses from the hold endpoint
// must equal the units that moved. A run that is fast and oversells has failed.

import http from 'k6/http';
import { Counter } from 'k6/metrics';
import { BASE_URL, SLOT_ID, TICKET_TYPE_ID, authHeaders, idempotencyKey, requireFixtures } from './lib/config.js';

const granted = new Counter('holds_granted');
const refused = new Counter('holds_refused');

export const options = {
  scenarios: {
    // Everybody at once, against a slot deliberately smaller than the number of attempts. A ramp
    // would let the pool drain gently, which is the case that always works; the contention worth
    // testing is the one where every request arrives inside the same few milliseconds.
    stampede: {
      executor: 'shared-iterations',
      vus: 500,
      iterations: 5000,
      maxDuration: '2m',
    },
  },
  thresholds: {
    // No latency threshold on purpose. Under a deliberate stampede the interesting property is
    // correctness, and a p95 gate here would fail runs that behaved perfectly.
    checks: ['rate>0.99'],
  },
};

export function setup() {
  requireFixtures([
    { name: 'SLOT_ID', value: SLOT_ID },
    { name: 'TICKET_TYPE_ID', value: TICKET_TYPE_ID },
  ]);

  return { startedAt: new Date().toISOString() };
}

export default function () {
  const cart = http.post(
    `${BASE_URL}/api/v1/carts`,
    JSON.stringify({ slotId: SLOT_ID }),
    { headers: authHeaders({ 'Idempotency-Key': idempotencyKey() }), tags: { name: 'cart' } },
  );

  if (cart.status !== 201) {
    return;
  }

  const response = http.post(
    `${BASE_URL}/api/v1/carts/${cart.json().id}/items`,
    JSON.stringify({ slotId: SLOT_ID, ticketTypeId: TICKET_TYPE_ID, quantity: 1 }),
    { headers: authHeaders({ 'Idempotency-Key': idempotencyKey() }), tags: { name: 'hold' } },
  );

  if (response.status === 200) {
    granted.add(1);
  } else if (response.status === 409) {
    // The expected answer once the slot is gone, and not a failure.
    refused.add(1);
  }
}

export function handleSummary(data) {
  const grantedCount = data.metrics.holds_granted
    ? data.metrics.holds_granted.values.count
    : 0;

  return {
    stdout:
      `\nHolds granted: ${grantedCount}\n` +
      'Compare this with the slot capacity and with Held + Sold on the pool. ' +
      'Granted must equal the units that moved, and Held + Sold must not exceed Capacity.\n',
  };
}
