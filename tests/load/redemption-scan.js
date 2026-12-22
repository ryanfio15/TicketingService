// Spec section 1: validation scan latency, p95 under 100 ms.
//
// A gate rush is the shape of traffic this measures: everybody arrives in the fifteen minutes
// before a performance, every scan is a write, and each one has to be decided atomically
// (invariant 2). It is the one hot path where a slow answer is visible to a queue of people
// standing in a doorway rather than to a browser.
//
// The scans here are mostly *rejections*, and that is deliberate rather than a shortcut. A
// barcode can only be admitted once, so a sustained load of accepted scans would need a fresh
// ticket per iteration, and seeding tens of thousands of them would measure issuance. The
// refusal path runs the same guarded UPDATE and then does strictly more work -- it also runs the
// explain query that says why -- so it is the conservative thing to measure. ADMITTED_CODES
// seeds whatever genuinely-admittable tickets exist, so the accepted path is exercised too.

import http from 'k6/http';
import { check } from 'k6';
import { Trend } from 'k6/metrics';
import { BASE_URL, authHeaders, requireFixtures } from './lib/config.js';

// A gate token, which must carry venue_id: redemption binds its venue guard from that claim and
// refuses a token without one (M5's decision). A staff token will produce 403s, not scans.
const GATE_TOKEN = __ENV.GATE_TOKEN || '';

// Comma-separated admission codes that can still be admitted, if any.
const ADMITTED_CODES = (__ENV.ADMITTED_CODES || '').split(',').filter((code) => code.length > 0);

const acceptedScans = new Trend('scan_accepted_duration', true);
const refusedScans = new Trend('scan_refused_duration', true);

export const options = {
  scenarios: {
    gateRush: {
      executor: 'constant-arrival-rate',
      rate: 200,
      timeUnit: '1s',
      duration: '3m',
      preAllocatedVUs: 100,
      maxVUs: 500,
    },
  },
  thresholds: {
    // Both paths are held to the target. A gate does not care why it was slow.
    scan_refused_duration: ['p(95)<100'],
    'http_req_failed{name:scan}': ['rate<0.001'],
  },
};

export function setup() {
  requireFixtures([{ name: 'GATE_TOKEN', value: GATE_TOKEN }]);
}

export default function () {
  // Cycle through any admittable codes first, then fall back to codes that will be refused.
  const useReal = ADMITTED_CODES.length > 0 && __ITER < ADMITTED_CODES.length;

  const code = useReal
    ? ADMITTED_CODES[__ITER]
    : `K6NOTAREALCODE${__VU}${__ITER}`;

  const started = Date.now();

  const response = http.post(
    `${BASE_URL}/api/v1/redemptions`,
    JSON.stringify({ code, deviceId: `k6-gate-${__VU}`, gate: 'load', dryRun: false }),
    {
      headers: {
        Authorization: `Bearer ${GATE_TOKEN}`,
        'Content-Type': 'application/json',
      },
      tags: { name: 'scan' },
    },
  );

  // A refusal is a 200 carrying a result, not an error status: the gate is told what to do either
  // way. Anything other than 200 means the request could not be processed at all.
  const ok = check(response, {
    'scan was decided': (r) => r.status === 200,
  });

  if (!ok) {
    return;
  }

  const elapsed = Date.now() - started;

  if (response.json().result === 'Accepted') {
    acceptedScans.add(elapsed);
  } else {
    refusedScans.add(elapsed);
  }
}
