// What a cost may be: a day of the job, the worker's own rate, cash within the limit, goods with their stock movement, and cash that counts in its drawer.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as commands from '../web/parts/construction/commands.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { dayReport } from '../web/parts/pos/reports.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { drawerFigures } from '../web/parts/shared/drawer.mjs';
import { newBusiness, refusedByStore } from './books-helper.mjs';
import { hardware, signedProject } from './construction-helper.mjs';
import { DAY, openShop } from './pos-helper.mjs';

const create = (contentType, data) => ({ op: 'create', contentType, id: crypto.randomUUID(), data });
const rawCost = (project, data, date = '2026-03-10') => create('projectCost', { Project: project, Kind: 'Other', BusinessDate: date, Period: date.slice(0, 7), Description: 'Raw', Qty: 1, Unit: 'lot', Rate: 100, VatRate: 0, PriceIncludesVat: true, PaidFrom: 'Payable', ...data });

/** A signed project, and a way to do the next thing as somebody else: `is('engineer')`. */
async function site(terms) {
  const business = await newBusiness();
  const { store, ctx } = business;
  const signed = await signedProject(business, terms && { terms });
  const people = { owner: ctx.user, engineer: { id: crypto.randomUUID(), name: 'Site', roles: ['Site engineer'] } };
  await store.batch([create('staff', { Name: 'Site', Position: 'Site engineer', UserId: people.engineer.id })]);
  const is = (who) => { store.user = people[who]; ctx.user = people[who]; };
  /** Sends the approval as the owner, as the dialog does. */
  const owner = { give: async (steps) => { const before = store.user; store.user = people.owner; try { await store.batch(steps); } finally { store.user = before; } } };
  const [{ id: approvedBy }] = await store.list('staff', { where: { UserId: people.owner.id } });
  const { project } = signed;
  return { ...signed, business, store, is, owner, approvedBy, does: (command, input) => business.do(command, { project, ...input }) };
}

const cash = (rate, more) => ({ kind: 'Other', description: 'Permit', rate, paidFrom: 'Cash', ...more });

test('A cost is dated within the job and not in the future', async () => {
  // The work starts on 5 March, before the contract is signed on the 10th. Today is the 12th.
  const { business, project, does, store } = await site({ retentionRate: 0.1, advanceRate: 0, startDate: '2026-03-05' });
  business.at('2026-03-12');
  await assert.rejects(() => does(commands.addCost, cash(100, { date: '2026-03-04' })), /started on.*not dated before/);
  await assert.rejects(() => does(commands.addCost, cash(100, { date: '2026-03-13' })), /still to come/);
  await refusedByStore(store, [rawCost(project, {}, '2026-03-04')], 422, /before the job started/);
  await refusedByStore(store, [rawCost(project, {}, '2026-03-13')], 422, /in the future/);
  for (const date of ['2026-03-05', '2026-03-12']) await does(commands.addCost, cash(100, { date }));
  assert.equal((await reports.costLedger(store, { project })).totals.paid, 200);
});

test('A job that starts after the contract takes costs from the day of the contract', async () => {
  const { project, does, store } = await site({ retentionRate: 0.1, advanceRate: 0, startDate: '2026-03-25' });
  await does(commands.addCost, cash(100, { date: '2026-03-10' }));
  await refusedByStore(store, [rawCost(project, {}, '2026-03-09')], 422, /before the job started/);
});

test('A worker is paid the own day rate of that day', async () => {
  const { project, business, does, store, is } = await site();
  const { id: worker } = await business.do(commands.addWorker, { name: 'Pedro', trade: 'Mason', dayRate: 750, from: '2026-01-01' });
  const { id: other } = await business.do(commands.addWorker, { name: 'Ramon', trade: 'Foreman', dayRate: 900, from: '2026-01-01' });
  await business.do(commands.setDayRate, { worker, dayRate: 800, from: '2026-03-20' });
  const rateOf = async (id, from = '2026-01-01') => (await store.list('workerRate', { where: { Worker: id, EffectiveFrom: from } }))[0].id;
  const day = (data) => rawCost(project, { Kind: 'Labour', Worker: worker, Unit: 'day', Rate: 750, PaidFrom: 'Wages', TimeKey: `${worker}|2026-03-10|${data.Overtime ? 'Overtime' : 'Day'}`, Place: 1, ...data });
  const own = await rateOf(worker);
  const rule = /own day rate that is in force/;
  await refusedByStore(store, [day({ DayRate: own, Rate: 900 })], 422, rule);
  await refusedByStore(store, [day({ DayRate: await rateOf(other), Rate: 900 })], 422, rule);
  await refusedByStore(store, [day({ DayRate: await rateOf(worker, '2026-03-20'), Rate: 800 })], 422, rule);
  await refusedByStore(store, [day({})], 422, rule);
  await assert.rejects(() => does(commands.addLabourDay, { rows: [{ worker, rate: 900 }] }), /paid 750\.00 a day/);

  is('engineer');
  await assert.rejects(() => does(commands.addCost, { kind: 'Labour', description: 'Helpers', rate: 5000, paidFrom: 'Payable' }), /by the name of each worker/);
  await refusedByStore(store, [rawCost(project, { Kind: 'Labour', Description: 'Helpers', Rate: 5000 })], 422, /name of the worker/);
  await assert.rejects(() => does(commands.addLabourDay, { rows: [{ worker, days: 0.25, rate: 1000, overtime: true }] }), /Only the office/);
  await refusedByStore(store, [day({ Overtime: true, Qty: 0.25, Rate: 1000 })], 422, rule);
  await refusedByStore(store, [day({ Overtime: true, Qty: 2, DayRate: own })], 422, /one more day/);
  // A day at 750.00 and two hours of overtime at the same rate: 750.00 + 187.50
  await does(commands.addLabourDay, { rows: [{ worker }] });
  await does(commands.addLabourDay, { rows: [{ worker, days: 0.25, overtime: true }] });
  assert.equal((await reports.labourSummary(store, { project })).total, 937.5);
});

test('Cash above the limit of the vouchers needs an approval, and all of a day counts together', async () => {
  // The usual limit is 1,000.00: 600 and 400 fit, one centavo more does not. 400 taken back leaves room for 400 again.
  const { project, does, store, is, owner, approvedBy } = await site();
  is('engineer');
  await does(commands.addCost, cash(600));
  const second = await does(commands.addCost, cash(400));
  await assert.rejects(() => does(commands.addCost, cash(0.01)), /needs the approval/);
  await refusedByStore(store, [rawCost(project, { PaidFrom: 'Cash', Rate: 0.01 })], 422, /already paid PHP 1000.*has to approve/);
  await refusedByStore(store, [rawCost(project, { PaidFrom: 'Bank', Rate: 0.01, ClerkDay: 'somebody|2020-01-01', ClerkTurn: 1 })], 422, /has to approve/);
  await refusedByStore(store, [rawCost(project, { PaidFrom: 'Cash', ApprovedBy: approvedBy })], 422, /only with an approval/);
  await does(commands.reverseCost, { cost: second.id, reason: 'Wrong bill' });
  await does(commands.addCost, cash(400));
  // What is bought on account is not paid yet, so it has no limit here.
  await does(commands.addCost, cash(5000, { paidFrom: 'Payable', supplier: await hardware(store) }));

  const { id } = await does(withApproval(commands.addCost, owner), cash(2500, { approvedBy, approvalReason: 'Delivery at the gate' }));
  const { Approval, ApprovedBy } = (await store.get(id)).data;
  assert.equal(ApprovedBy, approvedBy);
  // The approval was for 2,500 and is used up, and it is not for another project.
  await refusedByStore(store, [rawCost(project, { PaidFrom: 'Cash', Rate: 0.01, Approval })], 422, /at least 2500\.01/);
  is('owner');
  await does(commands.addCost, cash(9000));
});

test('One approval covers a whole day of wages paid at the site', async () => {
  // Three workers at 750.00 = 2,250.00
  const { business, does, store, project, is, owner, approvedBy } = await site();
  const workers = [];
  for (const name of ['Pedro', 'Ramon', 'Lito']) workers.push((await business.do(commands.addWorker, { name, trade: 'Mason', dayRate: 750, from: '2026-01-01' })).id);
  is('engineer');
  const day = { paidFrom: 'Cash', rows: workers.map((worker) => ({ worker })) };
  await assert.rejects(() => does(commands.addLabourDay, day), /needs the approval/);
  await does(withApproval(commands.addLabourDay, owner), { ...day, approvedBy, approvalReason: 'Saturday pay' });
  const costs = await store.list('projectCost', { where: { Project: project } });
  assert.equal(costs.length, 3);
  assert.equal(new Set(costs.map(({ data }) => data.Approval)).size, 1);
  assert.equal((await store.list('approval'))[0].data.Amount, 2250);
});

/** A shop with a till, stock and projects. A shift of the cashier is open with 1,000.00. */
async function wholeBusiness() {
  const shop = await openShop({ packageName: 'full', goods: { nails: { price: 20, cost: 12.5, opening: 40 } } });
  shop.as('owner');
  const shift = shop.shift;
  shop.shift = null;
  const { project } = await signedProject({ store: shop.store, do: (command, input) => shop.run(command, input) });
  shop.shift = shift;
  return { shop, project, does: (command, input) => shop.run(command, { project, ...input }) };
}

test('Goods from the stock need the movement that took them out for this project, at its value', async () => {
  // 10 of the nails at 12.50 = 125.00 go to the project. The stock was 40 x 12.50 = 500.00.
  const { shop, project, does } = await wholeBusiness();
  const lines = [shop.line('nails', 10)];
  await shop.run(stock.issueStock, { location: shop.place, lines });
  const [loose] = await shop.store.list('stockMove', { where: { Kind: 'Issue' } });
  await shop.run(stock.issueStock, { location: shop.place, lines, source: project });
  const [move] = await shop.store.list('stockMove', { where: { Kind: 'Issue', SourceId: project } });
  const raw = (data) => [rawCost(project, { Kind: 'Material', PaidFrom: 'Stock', Item: shop.items.nails, Qty: 10, Rate: 12.5, ...data }, DAY)];
  await refusedByStore(shop.store, raw({}), 422, /need the stock movement/);
  await refusedByStore(shop.store, raw({ StockMove: loose.id }), 422, /for this project/);
  await refusedByStore(shop.store, raw({ StockMove: move.id, Rate: 12 }), 422, /value of the stock movement/);
  await refusedByStore(shop.store, raw({ StockMove: move.id, PaidFrom: 'Payable' }), 422, /Only goods from the stock/);
  const { id, cost } = await does(commands.addCost, { kind: 'Material', paidFrom: 'Stock', stockMove: move.id });
  assert.equal(cost, 125);
  await refusedByStore(shop.store, raw({ StockMove: move.id }), 409, /OneCostPerMovement/);
  await assert.rejects(() => does(commands.reverseCost, { cost: id, reason: 'Not used' }), /Put the goods back/);
  await shop.run(stock.returnIssued, { move: move.id, qty: 10 });
  await does(commands.reverseCost, { cost: id, reason: 'Not used' });
  assert.equal((await reports.costLedger(shop.store, { project })).totals.cost, 0);
});

test('Cash of a project counts in the drawer it went through, cancelled entries included, and the shift closes on it', async () => {
  // 1,000 at opening. The client pays 5,000 and 700, and the 700 is cancelled. Costs of 800 and 300 are paid, and the 300 comes back.
  // 1,000 + 5,000 + 700 - 700 - 800 - 300 + 300 = 5,200. A cheque and a cost on account stay out of it.
  const { shop, does } = await wholeBusiness();
  await does(commands.billAdvance);
  await does(commands.collect, { amount: 5000, method: 'Cash' });
  const wrong = await does(commands.collect, { amount: 700, method: 'Cash' });
  await does(commands.cancelEntry, { entry: wrong.id, reason: 'Twice' });
  await does(commands.collect, { amount: 1000, method: 'Cheque' });
  await does(commands.addCost, cash(800));
  const back = await does(commands.addCost, cash(300));
  await does(commands.reverseCost, { cost: back.id, reason: 'Returned' });
  await does(commands.addCost, cash(9999, { paidFrom: 'Payable', supplier: await hardware(shop.store) }));

  shop.as('cashier');
  shop.store.user = shop.user;
  const { id } = await shop.store.get(shop.shift);
  const figures = await drawerFigures(shop.store, { id, ...(await shop.entry(id)) });
  assert.deepEqual([figures.expected.cash, figures.cashIn, figures.cashOut, figures.takenOutCash], [5200, 6000, 0, 1800]);
  assert.deepEqual(figures.takenOut.map((row) => [row.what, row.amount]).sort(), [['Project client', 700], ['Project cost', 300], ['Project cost', 800]]);
  await shop.run(till.closeShift, { shift: id, counted: { cash: 5200 } });
  const closed = await shop.entry(id);
  assert.deepEqual([closed.state, closed.ExpectedCash, closed.OverShort], ['Closed', 5200, 0]);
  const { cash: day } = await dayReport(shop.store, { date: DAY });
  assert.deepEqual([day.expectedCash, day.countedCash], [5200, 5200]);

  // The report of a closed shift is final: nothing goes into it any more, and what is taken back needs another open shift.
  shop.as('owner');
  await assert.rejects(() => does(commands.addCost, cash(10)), /closed/);
});

test('Only the cashier of the shift, a supervisor or the owner uses its drawer for a project', async () => {
  const { shop, project } = await wholeBusiness();
  shop.as('bookkeeper');
  await assert.rejects(() => shop.run(commands.addCost, { project, ...cash(100) }), /Only the owner or a supervisor may use the drawer of somebody else/);
  shop.as('supervisor');
  await shop.run(commands.addCost, { project, ...cash(100) });
  await assert.rejects(() => shop.run(commands.addCost, { project, ...cash(100), date: '2026-07-05' }), /date of its shift|started on/);
  assert.equal((await reports.costLedger(shop.store, { project })).totals.paid, 100);
});
