// Shared configuration and helpers for the load scripts.
//
// Kept in one place so a change to the auth shape or the base URL does not have to be made four
// times and get it wrong once.

export const BASE_URL = __ENV.BASE_URL || 'http://localhost:5070';

// A staff access token. Passed in rather than minted here: the scripts must exercise the real
// authentication path, and a script that could mint its own tokens would be asserting against a
// configuration no caller uses (ADR 0007's rule, applied to load tests).
export const TOKEN = __ENV.TOKEN || '';

// Fixtures the scripts read. Seeded out of band, because creating them inside the test would
// measure catalogue writes while claiming to measure availability reads.
export const SLOT_ID = __ENV.SLOT_ID || '';
export const TICKET_TYPE_ID = __ENV.TICKET_TYPE_ID || '';

export function authHeaders(extra) {
  return Object.assign(
    {
      Authorization: `Bearer ${TOKEN}`,
      'Content-Type': 'application/json',
    },
    extra || {},
  );
}

// A fresh idempotency key per request. The API requires one on every cart and checkout POST, and
// reusing one would make the second request a replay of the first -- which would look like a very
// fast endpoint and measure nothing. The random part keeps two load machines apart: their users
// have the same numbers.
const RUN = Math.random().toString(36).slice(2);

export function idempotencyKey() {
  return `k6-${RUN}-${__VU}-${__ITER}-${Date.now()}`;
}

export function requireFixtures(names) {
  const missing = names.filter((name) => !name.value);

  if (missing.length > 0) {
    throw new Error(
      `Missing fixtures: ${missing.map((m) => m.name).join(', ')}. ` +
        'Seed them and pass them as environment variables; see tests/load/README.md.',
    );
  }
}
