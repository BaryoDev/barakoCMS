// The guest ledger, kept sums and the searches that need a real barakoCMS to decide. Skipped unless a server is named:
//   SUITE_SERVER=http://127.0.0.1:5160 SUITE_USER=admin SUITE_PASSWORD=... node --test tests/hotel-ledger-server.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { CLOSED_SHIFT, countStillIn, stillIn } from '../web/engine/still-in.mjs';
import { keepBillSums } from '../web/parts/hotel/commands/bill-sums.mjs';
import { customerAccounts, guestLedger, openBookings, pastBookings } from '../web/parts/hotel/reports.mjs';
import { findCustomers } from '../web/parts/shared/find-customers.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { Rush } from '../tools/rush.mjs';
import { asCount, plainCount } from './many-years.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set', timeout: 600_000 };
const HAS = { ne: 'no value at all' };

test('On a real server the ledger is what a plain count gives, with and without kept sums, and what is long ago is found', live, async () => {
  const hotel = new Rush({ baseUrl: SUITE_SERVER, username: SUITE_USER, password: SUITE_PASSWORD, roomCount: 12, sends: 4 });
  await hotel.start();
  const store = hotel.owner;
  const ctx = hotel.ctx(store, hotel.shift);
  const today = ctx.businessDate;
  const cash = hotel.ids.Cash;
  const bills = [];
  for (let i = 0; i < 8; i += 1) bills.push(await hotel.booking([hotel.rooms[i]], 1 + (i % 3), {}));
  await hotel.do('takePayment', { booking: bills[0], method: cash, amount: 1120 });
  const { payment } = await hotel.do('takePayment', { booking: bills[1], method: cash, amount: 500 });
  await hotel.do('voidPayment', { payment, reason: 'Wrong bill' });
  await hotel.do('takeDeposit', { booking: bills[2], method: cash, amount: 300 });
  const { id: extra } = await hotel.do('addCharge', { booking: bills[3], kind: 'Other', description: 'Telephone', unitPrice: 100 });
  assert.ok(extra);
  await hotel.do('voidCharge', { line: extra, reason: 'Not used' });

  const days = [addDays(today, -1), today, addDays(today, 1), addDays(today, 3)];
  const same = async (what) => {
    for (const date of days) assert.deepEqual(asCount(await guestLedger(store, { date }, ctx)), await plainCount(store, date), `${what}, ${date}`);
  };
  assert.ok((await plainCount(store, today)).bills.length >= 7);
  await same('nothing kept');

  // The end of this month and of the next one may be days still to come: whatever is dated until then is in the sums, and taken off again.
  const keep = async () => { await keepBillSums(store, ctx, addDays(today, 45)); return (await store.list('keptBalance', { where: { Of: 'guestLedger', Part: 0 } })).length; };
  const kept = await keep();
  assert.ok(kept >= 1);
  assert.equal(await keep(), kept, 'what is right is not kept twice');
  await same('kept');
  await hotel.do('takePayment', { booking: bills[4], method: cash, amount: 70 });
  await same('a payment after it was kept');
  assert.ok(await keep() > kept);
  await same('kept again');

  const accounts = await customerAccounts(store, { date: today }, ctx);
  assert.ok(Array.isArray(accounts.rows));

  // What the server finds by itself.
  const bookings = await store.list('booking');
  assert.equal(await countStillIn(store, 'booking', { ended: [{ Staying: true }, { Staying: false }, { EndReason: HAS }] }), bookings.filter((b) => b.state === 'Reserved').length);
  assert.deepEqual((await openBookings(store, today)).map((b) => b.id).sort(), bookings.filter((b) => ['Reserved', 'InHouse'].includes(b.state)).map((b) => b.id).sort());
  const shifts = await store.list('shift');
  assert.equal(await countStillIn(store, 'shift', { ended: CLOSED_SHIFT }), shifts.filter((s) => s.state === 'Open').length);
  assert.ok((await stillIn(store, 'shift', { state: 'Open', ended: CLOSED_SHIFT })).some((s) => s.id === hotel.shift));
  assert.equal((await store.list('folioLine', { where: { VoidReason: HAS } })).length, (await store.list('folioLine', { state: 'Voided' })).length);
  const [{ data }] = bookings;
  assert.ok((await store.list('booking', { where: { GuestName: { contains: data.GuestName.slice(1, 5).toUpperCase() } } })).length > 0);
  const customer = await store.get(data.Customer);
  assert.ok((await findCustomers(store, customer.data.LastName)).some((entry) => entry.id === customer.id));
  assert.ok((await pastBookings(store, { search: data.Number })).rows.some((row) => row.id === bookings[0].id));
});
