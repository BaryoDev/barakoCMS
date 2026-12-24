// The cash of a whole day at the till, worked out by hand for four kinds of day. Cash that one shift hands to the next is the same cash, so it counts once.
import test from 'node:test';
import assert from 'node:assert/strict';
import { depositToBank } from '../web/parts/books/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { dayReport } from '../web/parts/pos/reports.mjs';
import { tillDay } from '../web/parts/pos/screens/report-data.mjs';
import { DAY, openShop } from './pos-helper.mjs';

async function counter() {
  const shop = await openShop({ goods: { coin: { price: 1, cost: 0.5, service: true } }, packageName: 'full', openingCash: null });
  const at = (shift, who) => { shop.shift = shift; shop.as(who); };
  return {
    shop,
    async open(cash, { drawer = 'Store', who = 'cashier' } = {}) {
      at(null, who);
      return (await shop.run(till.openShift, { drawer, cashier: shop.staff[who === 'cashier' ? 'Cashier' : 'Supervisor'], openingCash: cash, businessDate: DAY })).id;
    },
    async close(shift, cash, { note, who = 'cashier' } = {}) { at(shift, who); await shop.run(till.closeShift, { shift, counted: { cash }, note }); },
    async take(shift, amount, who = 'cashier') { at(shift, who); return shop.sell([shop.line('coin', amount)]); },
    async giveBack(shift, sale, amount) {
      at(shift, 'cashier');
      const [line] = await shop.rows('saleLine', { Sale: sale.id });
      return shop.run(till.returnGoods, { sale: sale.id, reason: 'Too many', approvedBy: shop.staff.Owner, lines: [{ line: line.id, qty: amount }], refunds: shop.cash() });
    },
    async bank(shift, amount) { at(shift, 'supervisor'); await shop.run(depositToBank, { amount, bank: 'Sample Bank' }); },
    day: () => dayReport(shop.store, { date: DAY }),
  };
}

const opening = ({ cash }) => [cash.openingCash, cash.cashIn, cash.cashOut, cash.takenOutCash];
const between = ({ cash }) => [cash.handedOver, cash.takenBetween, cash.addedBetween];
const result = ({ cash }) => [cash.expectedCash, cash.countedCash, cash.overShort];

test('One shift: opening, plus cash in, less cash out', async () => {
  // 1,000 at opening, 1,500 and 620 come in, 120 goes back to a customer, 800 to the bank: 2,200 should be there. 2,190 is counted: 10 short.
  const c = await counter();
  const shift = await c.open(1000);
  const sale = await c.take(shift, 1500);
  await c.take(shift, 620);
  await c.giveBack(shift, sale, 120);
  await c.bank(shift, 800);
  assert.deepEqual(result(await c.day()), [2200, null, null]);
  await c.close(shift, 2190, { note: 'Change' });
  const report = await c.day();
  assert.equal(report.drawers.length, 1);
  assert.deepEqual([opening(report), between(report), result(report)], [[1000, 2120, 120, 800], [0, 0, 0], [2200, 2190, -10]]);
});

test('Three shifts that hand over: the cash handed over counts once, and money taken to the bank in between is shown', async () => {
  // Morning: 2,000 + 3,000 = 5,000, counted 5,000. 3,000 goes to the bank before the next shift opens with 2,000.
  // Afternoon: 2,000 + 1,500 - 200 = 3,300, counted 3,310, so 10 over. All 3,310 is handed over.
  // Night: 3,310 + 500 - 1,000 to the bank during the shift = 2,810, counted 2,805, so 5 short.
  // Day: 2,000 + 5,000 - 200 - 1,000 - 3,000 = 2,800 should be there and 2,805 is: 5 over. Added up shift by shift it said 11,110 and 11,115.
  const c = await counter();
  const morning = await c.open(2000);
  const sale = await c.take(morning, 3000);
  await c.close(morning, 5000);
  const afternoon = await c.open(2000);
  await c.take(afternoon, 1500);
  await c.giveBack(afternoon, sale, 200);
  await c.close(afternoon, 3310, { note: 'Ten more' });
  const night = await c.open(3310);
  await c.take(night, 500);
  await c.bank(night, 1000);
  assert.deepEqual(result(await c.day()), [2800, null, null]);
  await c.close(night, 2805, { note: 'Change' });

  const report = await c.day();
  assert.equal(report.drawers.length, 3);
  assert.deepEqual([opening(report), between(report), result(report)], [[2000, 5000, 200, 1000], [5310, 3000, 0], [2800, 2805, 5]]);
  assert.deepEqual(report.drawers.map((s) => [s.opening, s.expected, s.counted, s.overShort]).sort((a, b) => b[1] - a[1]), [[2000, 5000, 5000, 0], [2000, 3300, 3310, 10], [3310, 2810, 2805, -5]]);
  assert.deepEqual(result(await tillDay(c.shop.store, { date: DAY })), [2800, 2805, 5]);
  // The cash belongs to the drawers and not to one cashier, so it is left out when only one is asked for.
  assert.equal((await tillDay(c.shop.store, { date: DAY, cashier: c.shop.staff.Cashier })).cash, null);
});

test('Two tills side by side are added up, and each hands over only to itself', async () => {
  // Store: 1,000 + 1,200 = 2,200, counted 2,200. The next shift opens with 2,300, so 100 of change was put in. + 400 = 2,700, counted 2,700.
  // Counter 2: 500 + 300 = 800 the whole day, counted 795, so 5 short.
  // Day: 1,000 + 500 at opening, 1,900 in, 100 put in = 3,500 should be there. 2,700 + 795 = 3,495 is: 5 short.
  const c = await counter();
  const first = await c.open(1000);
  const second = await c.open(500, { drawer: 'Counter 2', who: 'supervisor' });
  await c.take(first, 1200);
  await c.take(second, 300, 'supervisor');
  await c.close(first, 2200);
  const evening = await c.open(2300);
  await c.take(evening, 400);
  await c.close(second, 795, { note: 'Change', who: 'supervisor' });
  await c.close(evening, 2700);
  const report = await c.day();
  assert.equal(report.drawers.length, 3);
  assert.deepEqual([opening(report), between(report), result(report)], [[1500, 1900, 0, 0], [2200, 0, 100], [3500, 3495, -5]]);
});

test('A bank deposit of all that was counted leaves only what the next shift opens with', async () => {
  // Morning: 500 + 700 = 1,200, counted 1,200. 1,200 goes to the bank and 300 of new change comes in: 900 less. Afternoon: 300 + 250 = 550, counted 550.
  // Day: 500 + 950 - 900 = 550.
  const c = await counter();
  const morning = await c.open(500);
  await c.take(morning, 700);
  await c.close(morning, 1200);
  const afternoon = await c.open(300);
  await c.take(afternoon, 250);
  await c.close(afternoon, 550);
  const report = await c.day();
  assert.deepEqual([opening(report), between(report), result(report)], [[500, 950, 0, 0], [300, 900, 0], [550, 550, 0]]);
});
