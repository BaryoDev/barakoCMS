// Ranges in list(), the same answers from both stores. On a running server the same filters are asked of the server too:
//   SUITE_SERVER=... SUITE_PASSWORD=... node --test tests/filters.test.mjs      (user admin, or SUITE_USER)
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { LocalStore, StoreError } from '../web/engine/local-store.mjs';
import { OWNER, Hotel, day, packageDocument, selfTransitions } from './hotel-helper.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER && SUITE_PASSWORD ? false : 'SUITE_SERVER and SUITE_PASSWORD are not set' };

const guests = [
  { LastName: 'Abad', Phone: '0917-1', CreditLimit: 100 }, { LastName: 'Bato', Phone: '0918-2', CreditLimit: 900 }, { LastName: 'Cruz', CreditLimit: 1000 }, { LastName: 'Dela Cruz', Phone: '50%_off' },
];
/** Each question with the last names it finds. */
const QUESTIONS = [
  [{ CreditLimit: { gte: 900 } }, 'Bato,Cruz'], [{ CreditLimit: { gt: 100, lt: 1000 } }, 'Bato'], [{ CreditLimit: { lte: 900 } }, 'Abad,Bato'], [{ CreditLimit: { ne: 900 } }, 'Abad,Cruz'],
  [{ LastName: { contains: 'CRU' } }, 'Cruz,Dela Cruz'], [{ LastName: { contains: 'cruz' }, CreditLimit: { gte: 1 } }, 'Cruz'], [{ Phone: { contains: '%_' } }, 'Dela Cruz'], [{ LastName: { eq: 'Bato' } }, 'Bato'],
  [{ BirthDate: { gte: '1990-01-01', lte: '1999-12-31' } }, 'Bato'], [{ CreditLimit: null }, 'Dela Cruz'],
];

async function asked(store, mark) {
  const steps = guests.map((data, i) => ({ op: 'create', contentType: 'customer', id: crypto.randomUUID(), data: { ...data, FirstName: mark, ...(i < 2 && { BirthDate: ['1989-12-31', '1995-06-01'][i] }) } }));
  // Only somebody who is on the staff list as the owner may write a credit limit.
  steps.unshift({ op: 'create', contentType: 'staff', id: crypto.randomUUID(), data: { Name: `Owner ${mark}`, Position: 'Owner', UserId: store.user.id } });
  await store.batch(steps, { key: crypto.randomUUID() });
  for (const [where, names] of QUESTIONS) {
    const found = await store.list('customer', { where: { FirstName: mark, ...where } });
    assert.equal(found.map((e) => e.data.LastName).sort().join(), names, JSON.stringify(where));
  }
}

test('A list takes ranges, and an entry without the value matches none of them', async () => {
  await asked(new LocalStore(packageDocument, { user: OWNER, selfTransitions }), 'Local');
});

test('The server gives the same answers', live, async () => {
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
  await store.login(SUITE_USER, SUITE_PASSWORD);
  await asked(store, `T${Date.now()}`);
});

test('A filter that cannot be right is refused and never ignored', async () => {
  const { store } = await Hotel.open();
  const refused = (where, message) => assert.rejects(store.list('booking', { where }), (error) => error instanceof StoreError && error.status === 400 && message.test(error.message));
  await refused({ Arrival: { from: day(0) } }, /Unknown operator 'from'/);
  await refused({ Arrival: {} }, /is empty/);
  await refused({ GuestName: { gte: 'M' } }, /number or a date/);
  await refused({ Arrival: { gte: null } }, /needs a value/);
  await refused({ Nothing: { gte: 1 } }, /does not declare 'Nothing'/);
});

/** A server that answers from a list, and keeps what it was asked. */
function fakeServer(count) {
  const calls = [];
  const fetch = async (url) => {
    const query = new URL(url, 'http://x').searchParams;
    calls.push(query);
    const [page, size] = [Number(query.get('page')), Number(query.get('pageSize'))];
    const items = Array.from({ length: Math.max(0, Math.min(size, count - (page - 1) * size)) }, (_, i) => ({ id: `${(page - 1) * size + i}`, contentType: 'roomNight', data: { Night: day(0) }, lifecycleState: 'Held' }));
    return new Response(JSON.stringify({ items, totalItems: count }), { status: 200 });
  };
  return { calls, store: new ApiStore({ baseUrl: 'http://x', packageDocument, fetch }) };
}

test('Ranges go to the server, five filters at most, and pages after the first come side by side', async () => {
  const { calls, store } = fakeServer(850);
  const found = await store.list('roomNight', { where: { Night: { gte: day(0), lte: day(13) }, Hold: { ne: 'x' }, Note: { ne: 'x' }, RateName: { ne: 'x' }, Room: { ne: 'x' } } });
  assert.equal(calls.length, 9);
  const filters = [...calls[0]].filter(([name]) => name.startsWith('filter'));
  assert.deepEqual(filters.slice(0, 2), [['filter[Night][gte]', day(0)], ['filter[Night][lte]', day(13)]]);
  assert.equal(filters.length, 5);
  // The rest is looked at here, and these entries have no Hold.
  assert.equal(found.length, 0);
  assert.equal((await fakeServer(850).store.list('roomNight', { where: { Night: { gte: day(0) } } })).length, 850);
});

test('One entry is asked for as one entry', async () => {
  const { calls, store } = fakeServer(850);
  const found = await store.list('roomNight', { limit: 1 });
  assert.deepEqual([found.length, found.capped, calls.length, calls[0].get('pageSize')], [1, true, 1, '1']);
});
