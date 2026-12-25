// The cash of a whole day, worked out by hand for three kinds of day. Cash that one shift hands to the next is the same cash, so it counts once.
import test from 'node:test';
import assert from 'node:assert/strict';
import { run } from '../web/engine/run.mjs';
import { depositToBank } from '../web/parts/books/commands.mjs';
import { dayReport, multiShiftSummary } from '../web/parts/hotel/reports.mjs';
import { CLERK, Hotel, OWNER, day } from './hotel-helper.mjs';

async function desk() {
  const hotel = (await Hotel.open({ shift: false })).as(OWNER);
  const does = (name, input, shift) => { hotel.ctx.shift = shift; return hotel.do(name, input); };
  let booking;
  return {
    hotel,
    open: async (openingCash, time, drawer = 'Front desk', user = OWNER) => {
      hotel.at(0, time).as(user);
      try { return (await does('openShift', { drawer, openingCash }, null)).shift; } finally { hotel.as(OWNER); }
    },
    close: (shift, cash, time, note) => { hotel.at(0, time); return does('closeShift', { shift, counted: { cash }, note }, shift); },
    async take(shift, amount) {
      hotel.ctx.shift = shift;
      booking ??= await hotel.book({ nights: 20 });
      return (await does('takePayment', { booking, method: hotel.ids.Cash, amount }, shift)).payment;
    },
    refund: (shift, payment, amount) => does('refundPayment', { payment, amount, reason: 'Paid too much' }, shift),
    bank: (shift, amount) => { hotel.ctx.shift = shift; return run(hotel.store, depositToBank, { amount, bank: 'Sample Bank' }, hotel.ctx); },
    day: () => dayReport(hotel.store, { date: day(0) }),
  };
}

const opening = (r) => [r.openingCash, r.cashIn, r.cashOut, r.takenOutCash];
const between = (r) => [r.handedOver, r.takenBetween, r.addedBetween];
const result = (r) => [r.expectedCash, r.countedCash, r.overShort];

test('One shift: opening, plus cash in, less cash out', async () => {
  // 1,000 at opening, 1,500 and 620 come in, 120 goes back to a guest, 800 to the bank: 2,200 should be there. 2,190 is counted: 10 short.
  const d = await desk();
  const shift = await d.open(1000, '07:00');
  const paid = await d.take(shift, 1500);
  await d.take(shift, 620);
  await d.refund(shift, paid, 120);
  await d.bank(shift, 800);
  assert.deepEqual(result(await d.day()), [2200, null, null]);
  await d.close(shift, 2190, '20:00', 'Change');
  const report = await d.day();
  assert.equal(report.shifts.length, 1);
  assert.deepEqual([opening(report), between(report), result(report)], [[1000, 2120, 120, 800], [0, 0, 0], [2200, 2190, -10]]);
});

test('Three shifts that hand over: the cash handed over counts once, and money taken to the bank in between is shown', async () => {
  // Morning: 2,000 + 3,000 = 5,000, counted 5,000. 3,000 goes to the bank before the next shift opens with 2,000.
  // Afternoon: 2,000 + 1,500 - 200 = 3,300, counted 3,310, so 10 over. All 3,310 is handed over.
  // Night: 3,310 + 500 - 1,000 to the bank during the shift = 2,810, counted 2,805, so 5 short.
  // Day: 2,000 + 5,000 - 200 - 1,000 - 3,000 = 2,800 should be there and 2,805 is: 5 over, which is 10 over and 5 short.
  const d = await desk();
  const morning = await d.open(2000, '06:00');
  const paid = await d.take(morning, 3000);
  await d.close(morning, 5000, '14:00');
  const afternoon = await d.open(2000, '14:05');
  await d.take(afternoon, 1500);
  await d.refund(afternoon, paid, 200);
  await d.close(afternoon, 3310, '22:00', 'Ten more');
  const night = await d.open(3310, '22:05');
  await d.take(night, 500);
  await d.bank(night, 1000);
  assert.deepEqual(result(await d.day()), [2800, null, null]);
  await d.close(night, 2805, '23:50', 'Change');

  const report = await d.day();
  assert.equal(report.shifts.length, 3);
  assert.deepEqual([opening(report), between(report), result(report)], [[2000, 5000, 200, 1000], [5310, 3000, 0], [2800, 2805, 5]]);
  assert.deepEqual(report.shifts.map((s) => [s.openingCash, s.expectedCash, s.countedCash, s.overShort]), [[2000, 5000, 5000, 0], [2000, 3300, 3310, 10], [3310, 2810, 2805, -5]]);
  assert.deepEqual(report.handovers.map((h) => [h.drawer, h.counted, h.opened, h.change]), [['Front desk', 5000, 2000, -3000], ['Front desk', 3310, 3310, 0]]);
  // One shift by itself is as it was.
  assert.deepEqual(result(await dayReport(d.hotel.store, { shift: afternoon })), [3300, 3310, 10]);
  const { totals } = await multiShiftSummary(d.hotel.store, { shifts: [morning, afternoon, night] });
  assert.deepEqual([totals.cash, totals.takenOutCash, totals.overShort, totals.openingCash, totals.expectedCash, totals.countedCash], [4800, 1000, 5, undefined, undefined, undefined]);
});

test('Two drawers side by side are added up, and each hands over only to itself', async () => {
  // Front desk: 1,000 + 1,200 = 2,200, counted 2,200. The next shift opens with 2,300, so 100 of change was put in. + 400 = 2,700, counted 2,700.
  // Till: 500 + 300 = 800 the whole day, counted 795, so 5 short.
  // Day: 1,000 + 500 at opening, 1,900 in, 100 put in = 3,500 should be there. 2,700 + 795 = 3,495 is: 5 short.
  const d = await desk();
  const front = await d.open(1000, '07:00');
  const till = await d.open(500, '08:00', 'Till', CLERK);
  await d.take(front, 1200);
  await d.take(till, 300);
  await d.close(front, 2200, '15:00');
  const evening = await d.open(2300, '15:05', 'Front desk');
  await d.take(evening, 400);
  await d.close(till, 795, '20:00', 'Change');
  await d.close(evening, 2700, '22:00');
  const report = await d.day();
  assert.equal(report.shifts.length, 3);
  assert.deepEqual([opening(report), between(report), result(report)], [[1500, 1900, 0, 0], [2200, 0, 100], [3500, 3495, -5]]);
});

test('A drawer written a little differently is the same drawer, but two that are open at once are two', async () => {
  const d = await desk();
  const first = await d.open(1000, '07:00', 'Front desk');
  const other = await d.open(700, '08:00', 'FRONT DESK', CLERK);
  await d.close(first, 1000, '12:00');
  const next = await d.open(1000, '12:05', 'front  desk');
  for (const [shift, cash] of [[other, 700], [next, 1000]]) await d.close(shift, cash, '18:00');
  const report = await d.day();
  assert.equal(report.shifts.length, 3);
  assert.deepEqual([report.openingCash, ...between(report), ...result(report)], [1700, 1000, 0, 0, 1700, 1700, 0]);
});
