// Two clerks do two things that do not go together, at the same moment, on a running barakoCMS. Skipped unless a server is named:
//   SUITE_SERVER=http://127.0.0.1:5160 SUITE_USER=admin SUITE_PASSWORD=... node --test tests/hotel-races.server.test.mjs
// Both clerks have read the bill before either of them saves, so every round is a real race: none depends on lucky timing.
import test from 'node:test';
import assert from 'node:assert/strict';
import { run } from '../web/engine/run.mjs';
import { bill } from '../web/parts/hotel/reports.mjs';
import { Rush } from '../tools/rush.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set', timeout: 900_000 };
const ROUNDS = 50;
const AT_ONCE = 5;
const REFUSALS = [400, 409, 422];

const plus = (day, count) => new Date(Date.parse(`${day}T00:00:00Z`) + count * 86_400_000).toISOString().slice(0, 10);
const isIn = (state) => (entry) => entry.state === state;
let started;
const start = () => (started ??= (async () => {
  const hotel = new Rush({ baseUrl: SUITE_SERVER, username: SUITE_USER, password: SUITE_PASSWORD, roomCount: 3 * ROUNDS + 1, sends: 6 });
  await hotel.start();
  return hotel;
})());

/** Each act is [command, input, store, shift]. All are worked out first, and only then sent together. */
async function race(hotel, round, acts) {
  const ready = await Promise.all(acts.map(async ([name, input, store = hotel.device(), shift = hotel.shift]) => {
    const { steps, key } = await hotel.command(name, input)(store, input, hotel.ctx(store, shift));
    return () => store.batch(steps, { key }).then(() => ({ through: true }), (error) => ({ status: error.status, message: error.message }));
  }));
  // Who is first changes from round to round
  const order = round % 2 === 0 ? ready : ready.toReversed();
  const answers = await Promise.all(order.map((send) => send()));
  return round % 2 === 0 ? answers : answers.toReversed();
}

/** play(hotel, round) gives { answers, wrong }, where wrong says what is not right afterwards, or is null. */
async function rounds(play, atOnce = AT_ONCE) {
  const hotel = await start();
  const played = [];
  for (let from = 0; from < ROUNDS; from += atOnce) played.push(...await Promise.all(Array.from({ length: atOnce }, (_, i) => play(hotel, from + i))));
  assert.equal(played.length, ROUNDS);
  const answers = played.flatMap((one) => one.answers);
  assert.equal(answers.length, 2 * ROUNDS);
  assert.deepEqual(answers.filter((answer) => !answer.through && !REFUSALS.includes(answer.status)), [], 'every refusal is an answer, not a fault');
  assert.ok(played.every((one) => one.answers.some((answer) => answer.through)), 'one of the two gets through');
  const wrong = played.map((one) => one.wrong).filter(Boolean);
  assert.equal(wrong.length, 0, `${wrong.length} of ${ROUNDS} rounds went wrong. The first: ${wrong[0]}`);
}

const paidStay = async (hotel, room, more = {}) => {
  const booking = await hotel.booking([hotel.rooms[room]], 1, { input: more });
  const { payment } = await hotel.do('takePayment', { booking, method: hotel.ids.Cash, amount: 1120 });
  return { booking, payment };
};

test('A charge and a check-out at once never let a guest leave with an open bill nobody approved', live, () => rounds(async (hotel, round) => {
  const { booking } = await paidStay(hotel, round);
  const answers = await race(hotel, round, [['addCharge', { booking, kind: 'Other', description: 'Telephone', unitPrice: 100 }], ['checkOut', { booking }]]);
  const [{ state }, { totals }] = [await hotel.owner.get(booking), await bill(hotel.owner, { booking })];
  return { answers, wrong: state === 'CheckedOut' && totals.balance !== 0 ? `the guest left with ${totals.balance} open` : null };
}));

test('A payment and the close of its shift at once never leave the payment out of the count', live, () => rounds(async (hotel, round) => {
  const one = await hotel.secondClerk();
  const { shift } = await hotel.do('openShift', { drawer: `Race ${hotel.mark} ${round}`, openingCash: 0, cashier: one.staff }, { store: hotel.device(one.store) });
  const arrival = plus(hotel.today, 100 + round);
  const booking = await hotel.booking([hotel.rooms[2 * ROUNDS]], 1, { input: { arrival, departure: plus(arrival, 1), checkInNow: false } });
  const answers = await race(hotel, round, [
    ['takePayment', { booking, method: hotel.ids.Cash, amount: 100 }, hotel.device(one.store), shift], ['closeShift', { shift, counted: { cash: 0 }, note: 'Race' }, hotel.device(one.store), shift],
  ]);
  const [{ state, data }, payments] = [await hotel.owner.get(shift), await hotel.owner.list('payment', { where: { Shift: shift }, state: 'Posted' })];
  const paid = payments.reduce((total, payment) => total + payment.data.Amount, 0);
  // One person has one open shift, so the rounds of this race come one after another
  if (state === 'Open') await hotel.do('closeShift', { shift, counted: { cash: paid }, note: 'Race' }, { store: hotel.device(one.store), shift });
  return { answers, wrong: state === 'Closed' && data.ExpectedCash !== paid ? `the shift counted ${data.ExpectedCash} and holds ${paid}` : null };
}, 1));

test('A refund and a void of one payment at once give the money back once', live, () => rounds(async (hotel, round) => {
  const arrival = plus(hotel.today, 200 + round);
  const { booking, payment } = await paidStay(hotel, 2 * ROUNDS, { arrival, departure: plus(arrival, 1), checkInNow: false });
  const reason = 'Paid twice';
  const answers = await race(hotel, round, [['refundPayment', { payment, reason, approvedBy: hotel.ids.Supervisor }], ['voidPayment', { payment, reason }, hotel.device(hotel.supervisor)]]);
  const { totals } = await bill(hotel.owner, { booking });
  return { answers, wrong: totals.balance !== 1120 ? `the guest owes ${totals.balance} for a stay of 1120` : null };
}));

test('A longer stay and a check-out at once never leave a room held for a guest who left', live, () => rounds(async (hotel, round) => {
  const { booking } = await paidStay(hotel, ROUNDS + round);
  const answers = await race(hotel, round, [['extendStay', { booking, departure: plus(hotel.today, 2) }], ['checkOut', { booking }]]);
  const [{ state }, { nights }] = [await hotel.owner.get(booking), await hotel.folio(booking)];
  const held = nights.filter(isIn('Held')).length;
  return { answers, wrong: state === 'CheckedOut' && held !== 1 ? `the guest left and still holds ${held} nights` : null };
}));

test('A cancel and a payment at once never leave money behind that nobody was told to give back', live, () => rounds(async (hotel, round) => {
  const arrival = plus(hotel.today, 300 + round);
  const booking = await hotel.booking([hotel.rooms[2 * ROUNDS]], 1, { input: { arrival, departure: plus(arrival, 1), checkInNow: false } });
  const answers = await race(hotel, round, [['cancelBooking', { booking, reason: 'Changed plans' }], ['takePayment', { booking, method: hotel.ids.Cash, amount: 500 }]]);
  const { state } = await hotel.owner.get(booking);
  return { answers, wrong: answers.every((answer) => answer.through) ? `the booking is ${state}, and the clerk who cancelled it did not see the payment` : null };
}));

test('A check-in and a cancel at once never leave a guest in a room of a cancelled booking', live, () => rounds(async (hotel, round) => {
  const booking = await hotel.booking([hotel.rooms[2 * ROUNDS + 1 + round]], 1, { input: { checkInNow: false } });
  const answers = await race(hotel, round, [['checkIn', { booking }], ['cancelBooking', { booking, reason: 'Changed plans' }]]);
  const [{ state }, { nights }, uses] = [await hotel.owner.get(booking), await hotel.folio(booking), await hotel.owner.list('roomUse', { where: { Booking: booking }, state: 'In' })];
  const [held, should] = [nights.filter(isIn('Held')).length, state === 'InHouse' ? 1 : 0];
  return { answers, wrong: held !== should || uses.length !== should ? `the booking is ${state}, holds ${held} nights and is in ${uses.length} rooms` : null };
}));
