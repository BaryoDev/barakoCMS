// A turn that was asked for and never taken: anybody can send one by hand. It must not hold up a bill, a drawer or the month.
import test from 'node:test';
import assert from 'node:assert/strict';
import { inTurn, turnsOf } from '../web/parts/shared/turns.mjs';
import { CLERK, Hotel, OWNER, SUPERVISOR, day } from './hotel-helper.mjs';

const id = () => crypto.randomUUID();
const ask = (hotel, data) => hotel.store.batch([{ op: 'create', contentType: 'turn', id: id(), data }], { key: id() });
const statesOf = async (hotel, where) => (await hotel.store.list('turn', { where })).map((turn) => turn.state).sort();

test('The next payment goes through although a turn on the bill and on the drawer was left behind', async () => {
  const hotel = await Hotel.open();
  await hotel.clerkAtWork();
  const booking = await hotel.book({ nights: 1 });
  await ask(hotel, { Bill: booking });
  await ask(hotel, { Shift: hotel.ctx.shift });
  assert.equal((await statesOf(hotel, { Bill: booking })).filter((state) => state === 'Asked').length, 1);
  await hotel.pay(booking, 1120);
  const [bill, drawer] = [await statesOf(hotel, { Bill: booking }), await statesOf(hotel, { Shift: hotel.ctx.shift })];
  assert.ok(bill.length > 1 && drawer.length > 1);
  assert.ok(![...bill, ...drawer].includes('Asked'));
  assert.equal(bill.filter((state) => state === 'Dropped').length, 1);
});

test('The owner closes a shift on which its cashier left a turn', async () => {
  const hotel = await Hotel.open();
  await hotel.clerkAtWork();
  await ask(hotel, { Shift: hotel.ctx.shift });
  hotel.as(OWNER);
  await hotel.do('closeShift', { shift: hotel.ctx.shift, counted: { cash: 1000 } });
  assert.equal((await hotel.store.get(hotel.ctx.shift)).state, 'Closed');
});

test('A change that was made meanwhile is still noticed on a bill where a turn was left', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 1 });
  await ask(hotel, { Bill: booking });
  const [left] = await hotel.store.list('turn', { where: { Bill: booking }, state: 'Asked' });
  await hotel.store.batch([{ op: 'transition', id: left.id, transition: 'Drop' }], { key: id() });
  const seen = new Map([[booking, await turnsOf(hotel.store, booking)]]);
  await hotel.pay(booking, 100);
  await assert.rejects(hotel.store.batch(inTurn(hotel.ctx, { bills: [booking] }, [], seen), { key: id() }), /Somebody else changed this/);
  const now = new Map([[booking, await turnsOf(hotel.store, booking)]]);
  await hotel.store.batch(inTurn(hotel.ctx, { bills: [booking] }, [], now), { key: id() });
});

test('Only who may use a drawer asks for a turn on it', async () => {
  const hotel = await Hotel.open();
  const owners = hotel.ctx.shift;
  hotel.as(CLERK);
  await assert.rejects(ask(hotel, { Shift: owners }), /drawer of somebody else/);
  await assert.rejects(ask(hotel, { Shift: id() }), /drawer of somebody else/);
  assert.equal((await statesOf(hotel, { Shift: owners })).filter((state) => state === 'Asked').length, 0);
  hotel.as(SUPERVISOR);
  await ask(hotel, { Shift: owners });
});

test('A turn that a clerk left held stops the next save on that bill, until the owner or a supervisor saves something there', async () => {
  const hotel = await Hotel.open();
  await hotel.clerkAtWork();
  const booking = await hotel.book({ nights: 1 });
  const left = id();
  await hotel.store.batch([{ op: 'create', contentType: 'turn', id: left, data: { Bill: booking } }, { op: 'transition', id: left, transition: 'Take' }], { key: id() });
  const byHand = { op: 'transition', id: left, transition: 'Clear' };
  await assert.rejects(hotel.pay(booking, 100), /left a change on this bill or shift half done\. The owner or a supervisor/);
  await assert.rejects(hotel.store.batch([byHand], { key: id() }), { status: 403 });
  assert.deepEqual((await statesOf(hotel, { Bill: booking })).filter((state) => state === 'Held'), ['Held']);

  hotel.as(SUPERVISOR);
  await hotel.pay(booking, 100);
  const states = await statesOf(hotel, { Bill: booking });
  assert.ok(states.length > 2);
  assert.ok(!states.includes('Held'));
  hotel.as(CLERK);
  await hotel.pay(booking, 100);
});
