// The same rules on a running barakoCMS, with many people posting at once. Skipped unless a server is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_USER=admin SUITE_PASSWORD=... node --test tests/construction-server.test.mjs
// Each run takes a year of its own after the last one in the books, and only years that are over can be closed: use a fresh server after a few runs.
// It has no tax setting yet, or one that says registered for VAT from 2020-01-01.
// The server needs the construction package installed, no shift that is still open, and the settings in package/dist/self-transitions.example.txt.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import { closeMonth, closeYear, depositToBank, payVoucher, postEntry, reopenMonth, setUpChart, voidVoucher, yearToClose } from '../web/parts/books/commands.mjs';
import { balanceSheet, incomeStatement, trialBalance } from '../web/parts/books/reports.mjs';
import * as commands from '../web/parts/construction/commands.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import { driver, inBooks, journalOf, packageDocument, refusedByStore, taxSettings } from './books-helper.mjs';
import { paySupplier } from '../web/parts/inventory/commands.mjs';
import { payables, supplierStatement } from '../web/parts/inventory/reports.mjs';
import { approvedVariation, hardware, rawEntry, rawProgress, signedProject } from './construction-helper.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set' };
const PEOPLE = 20;

let started;
const start = () => (started ??= (async () => {
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
  await store.login(SUITE_USER, SUITE_PASSWORD);
  // A month of its own for each run, so that a closed month of an earlier run is not in the way.
  const held = (await store.list('journal')).map((entry) => entry.data.Period).concat((await store.list('periodClose')).map((entry) => entry.data.Period), '2020-12').sort().at(-1);
  const year = Number(held.slice(0, 4)) + 1;
  const business = driver(store, { date: `${year}-03-10`, user: store.user });
  if ((await store.list('account')).length === 0) await business.do(setUpChart, {});
  if ((await store.list('taxSetting')).length === 0) await store.batch(taxSettings([{ from: '2020-01-01' }]), { key: crypto.randomUUID() });
  // Large vouchers go by the position in the staff list, and the administrator of a server is not in it.
  if ((await store.list('staff', { where: { UserId: store.user.id } })).length === 0) await store.batch([{ op: 'create', contentType: 'staff', id: crypto.randomUUID(), data: { Name: 'Server administrator', Position: 'Owner', UserId: store.user.id } }], { key: crypto.randomUUID() });
  return { business, store, year, date: `${year}-03-10` };
})());

/** Everyone sends at once. The answers by status, and how many got through. */
async function together(store, makeSteps) {
  const answers = await Promise.all(Array.from({ length: PEOPLE }, (_, index) => store.batch(makeSteps(index), { key: crypto.randomUUID() }).then(() => 200, (error) => error.status)));
  assert.equal(answers.length, PEOPLE);
  assert.ok(answers.every((status) => [200, 409, 422].includes(status)), `answers were ${[...new Set(answers)]}`);
  return answers.filter((status) => status === 200).length;
}

test('Billings, advances and collections posted at once never pass their limits', live, async () => {
  const { business, store, date } = await start();
  const { project, estimate, items: [a, b] } = await signedProject(business);
  const totals = async () => (await reports.contractLedger(store, { project })).totals;

  assert.equal(await together(store, () => [rawEntry(project, 2, { Kind: 'Advance', Advance: 20000 }, date)]), 1);
  // Every one of these would fit alone: 70 percent of the contract each
  assert.equal(await together(store, () => [rawProgress(project, 3, estimate, [[a, 112000, 70], [b, 112000, 70]], 0, date0(date, { Recovery: 15000 }))]), 1);
  // Places further on do not help while the figures they build on have moved
  assert.equal(await together(store, (index) => [rawProgress(project, 4 + index, estimate, [[a, 112000, 100], [b, 112000, 100]], 156800, date0(date, { Recovery: 5000 }))]), 1);
  // Billed net 20,000 + 224,000 - 22,400 - 20,000 = 201,600.00: one collection of 150,000.00 fits
  const [{ id: Pays }] = await store.list('projectEntry', { where: { Project: project, Seq: 4 } });
  assert.equal(await together(store, (index) => [rawEntry(project, 5 + (index % 2), { Kind: 'Collection', Pays, Collected: 150000, MethodKind: 'Cash' }, date)]), 1);
  await business.do(commands.completeProject, { project });
  assert.equal(await together(store, () => [rawEntry(project, 6, { Kind: 'Release', Release: 22400 }, date)]), 1);
  const held = await totals();
  assert.deepEqual([held.contract, held.billed, held.advance, held.recovered, held.released, held.collected, held.owed], [224000, 224000, 20000, 20000, 22400, 150000, 74000]);
});

const date0 = (date, more) => ({ ...more, BusinessDate: date, Period: date.slice(0, 7) });

test('Progress billed by several people at once through the command stays within the contract and keeps its places in order', live, async () => {
  const { business, store } = await start();
  const { project, items } = await signedProject(business);
  await business.do(commands.billAdvance, { project });
  const bill = (percent) => business.do(commands.billProgress, { project, percents: items.map((item) => ({ item, percent })) }).then(() => 'ok', (error) => error.status ?? error.name);
  const answers = await Promise.all([10, 20, 30, 40, 50, 60].map(bill));
  assert.ok(answers.filter((answer) => answer === 'ok').length >= 1);
  const { totals, rows } = await reports.contractLedger(store, { project });
  const progress = rows.filter((row) => row.kind === 'Progress');
  assert.equal(progress.length, answers.filter((answer) => answer === 'ok').length);
  assert.ok(totals.billed <= 224000 && totals.recovered <= totals.advance);
  assert.deepEqual(rows.map((row) => row.seq), rows.map((_, index) => index + 1));
});

test('The computed prices, the variation and the postings are the same on the server', live, async () => {
  const { business, store, date } = await start();
  const rates = { overheadRate: 0.08, contingencyRate: 0.03, profitRate: 0.1, vatRate: 0.12 };
  const { project, items, estimate } = await signedProject(business, { rates, items: [{ division: 'Concrete works', description: 'Footing', unit: 'cu m', qty: 12.5, material: 4410, labour: 800, equipment: 455 }] });
  assert.equal((await reports.estimateSheet(store, { estimate })).totals.total, 95965.13);
  await approvedVariation(business, project, [{ division: 'Concrete works', description: 'Less footing', unit: 'cu m', qty: -2.5, material: 4410, labour: 800, equipment: 455 }]);
  await business.do(commands.addCost, { project, workItem: items[0], kind: 'Material', description: 'Cement', qty: 100, unit: 'bag', rate: 280, vatRate: 0.12, paidFrom: 'Payable', supplier: await hardware(business.store) });
  const { id: worker } = await business.do(commands.addWorker, { name: 'Pedro Ramos', dayRate: 750 });
  await business.do(commands.addLabourDay, { project, rows: [{ worker, workItem: items[0] }] });
  await business.do(commands.billProgress, { project, percents: [{ item: items[0], percent: 50 }] });
  const cost = await business.do(commands.addCost, { project, kind: 'Other', description: 'Wrong', rate: 5, paidFrom: 'Cash' });
  await business.do(commands.reverseCost, { cost: cost.id, reason: 'Wrong' });
  // -2.5 x 7,677.21 = -19,193.03 (19,193.025)
  assert.equal((await reports.contractLedger(store, { project })).totals.contract, 76772.1);
  assert.equal((await business.do(commands.postDay, { date })).posted, true);
  assert.equal((await business.do(commands.postDay, { date })).posted, false);
  assert.equal((await trialBalance(store)).balanced, true);
  assert.equal((await balanceSheet(store)).balanced, true);
});

test('A closed month refuses every kind of posting on the server, and the year end empties income and expense', live, async () => {
  const { business, store, year, date } = await start();
  const { project } = await signedProject(business);
  const { id: voucher } = await business.do(payVoucher, { payee: 'Landlord', purpose: 'Rent', account: CODES.rent, amount: 2500 });
  await business.do(voidVoucher, { voucher, reason: 'Paid twice' });
  await business.do(postEntry, { description: 'Sale', lines: [{ account: CODES.cash, debit: 100 }, { account: CODES.otherIncome, credit: 100 }] });
  const period = date.slice(0, 7);
  business.at(`${year + 1}-01-15`);
  for (let open = await yearToClose(store, business.ctx); open && open < year; open = await yearToClose(store, business.ctx)) await business.do(closeYear, { year: open });
  const earlier = (await store.list('journal')).map((entry) => entry.data.Period).filter((month) => month < period).sort();
  const closed = new Set((await store.list('periodClose', { state: 'Closed' })).map((entry) => entry.data.Period));
  for (const month of new Set([...earlier.filter((held) => !closed.has(held)), period])) await business.do(closeMonth, { period: month });

  await refusedByStore(store, [{ ...journalOf([[CODES.cash, 1, 0], [CODES.otherIncome, 0, 1]], { date }) }], 422, /is closed/);
  await refusedByStore(store, [rawEntry(project, 2, { Kind: 'Advance', Advance: 5 }, date)], 422, /is closed/);
  await assert.rejects(() => business.do(payVoucher, { date, payee: 'X', purpose: 'X', account: CODES.rent, amount: 1 }), /is closed/);
  await business.do(reopenMonth, { period, note: 'Late bill' });
  await store.batch(inBooks([journalOf([[CODES.cash, 1, 0], [CODES.otherIncome, 0, 1]], { date })]));

  const { netIncome } = await incomeStatement(store, { from: `${year}-01-01`, to: `${year}-12-31` });
  await business.do(closeYear, { year });
  const rows = (await trialBalance(store, { to: `${year}-12-31` })).rows.filter((row) => ['Income', 'Expense'].includes(row.kind));
  assert.ok(rows.length >= 2);
  assert.ok(rows.every((row) => row.debit === 0 && row.credit === 0));
  assert.equal((await incomeStatement(store, { from: `${year}-01-01`, to: `${year}-12-31` })).netIncome, netIncome);
});

test('What was posted is never edited, not even by the administrator of the server', live, async () => {
  const { business, store, year } = await start();
  business.at(`${year + 1}-02-10`);
  const { project } = await signedProject(business);
  const { id: cost } = await business.do(commands.addCost, { project, kind: 'Other', description: 'Permit', rate: 1500, paidFrom: 'Cash' });
  const { id: unitCost } = await business.do(commands.saveUnitCost, { code: `X${year}`, name: 'X', unit: 'lot', labour: [{ name: 'Helper', unit: 'day', qty: 1, rate: 600 }] });
  const { id: worker } = await business.do(commands.addWorker, { name: 'Pedro Ramos', dayRate: 750 });
  const { id: voucher, journal } = await business.do(payVoucher, { payee: 'X', purpose: 'X', account: CODES.rent, amount: 5 });
  const { id: deposit } = await business.do(depositToBank, { amount: 5 });
  const [entry] = await store.list('projectEntry', { where: { Project: project } });
  const [rate] = await store.list('workerRate', { where: { Worker: worker } });
  const changes = [[entry.id, { Seq: 2 }], [cost, { Rate: 1 }], [unitCost, { Name: 'Y' }], [rate.id, { DayRate: 1 }], [voucher, { Payee: 'Y' }], [deposit, { Bank: 'Y' }], [journal, { Description: 'Y' }]];
  for (const [id, change] of changes) {
    const { data } = await store.get(id);
    const answer = await fetch(`${SUITE_SERVER}/api/contents/${id}`, {
      method: 'PUT', body: JSON.stringify({ data: { ...data, ...change } }), headers: { 'content-type': 'application/json', authorization: `Bearer ${store.session.token}` },
    });
    assert.equal(answer.status, 422, JSON.stringify(change));
    assert.match(await answer.text(), /never edited/, JSON.stringify(change));
    assert.deepEqual((await store.get(id)).data, data);
  }
});

test('What a project buys on account is owed to its supplier, an old cost gets one once, and the server holds both and the way to pay', live, async () => {
  const { business, store } = await start();
  const date = business.ctx.businessDate;
  const { project, items: [a] } = await signedProject(business, { terms: { retentionRate: 0, advanceRate: 0 } });
  const id = () => crypto.randomUUID();
  const make = (contentType, data) => ({ op: 'create', contentType, id: id(), data });
  const [yard, transfer] = [make('supplier', { Name: `Rental yard ${id()}`, TermsDays: 15 }), make('payMethod', { Name: `North bank ${id()}`, Kind: 'BankTransfer', Sort: 1 })];
  await store.batch([yard, transfer], { key: id() });
  const owedTo = async (supplier) => (await payables(store, { date }, business.ctx)).rows.find((row) => row.supplier === supplier)?.total ?? 0;
  const [nobody, supplier] = [await owedTo(''), yard.id];

  const { id: rent } = await business.do(commands.addCost, { project, kind: 'Equipment', description: 'Mixer', rate: 900, paidFrom: 'Payable', supplier });
  const old = make('projectCost', { Project: project, Kind: 'Material', ...date0(date), Description: 'Gravel', Party: 'Somebody', Qty: 1, Unit: 'lot', Rate: 250, VatRate: 0, PriceIncludesVat: true, PaidFrom: 'Payable' });
  await store.batch([old], { key: id() });
  assert.deepEqual([await owedTo(supplier), await owedTo('') - nobody], [900, 250]);
  const other = await hardware(store);
  const pays = (Supplier, Cost) => [make('supplierPayment', { Supplier, Cost, Method: transfer.id, MethodKind: 'BankTransfer', Amount: 1, Seq: 9, ...date0(date), PaidAt: business.ctx.now.toISOString() })];
  await refusedByStore(store, pays(other, rent), 422, /another supplier/);
  await refusedByStore(store, pays(supplier, old.id), 422, /another supplier/);
  await refusedByStore(store, [make('costSupplier', { Cost: rent, Supplier: other, DueDate: date })], 422, /already names its supplier/);
  await business.do(commands.nameSupplier, { costs: [old.id], supplier });
  await refusedByStore(store, [make('costSupplier', { Cost: old.id, Supplier: other, DueDate: date })], 409, /./);
  assert.deepEqual([await owedTo(supplier), await owedTo('') - nobody], [1150, 0]);
  for (const [cost, amount] of [[rent, 400], [rent, 500], [old.id, 250]]) await business.do(paySupplier, { supplier, cost, amount, method: transfer.id });
  assert.equal(await owedTo(supplier), 0);
  assert.deepEqual((await supplierStatement(store, { supplier })).rows.map((row) => row.amount), [900, 250, -400, -500, -250]);

  await business.do(commands.billProgress, { project, percents: [{ item: a, percent: 100 }] });
  const [billing] = await store.list('projectEntry', { where: { Project: project, Kind: 'Progress' } });
  await refusedByStore(store, [rawEntry(project, 3, { Kind: 'Collection', Pays: billing.id, Collected: 1, MethodKind: 'Cash', Method: transfer.id }, date)], 422, /not that of the method/);
  const { id: entry } = await business.do(commands.collect, { project, amount: 100, method: transfer.id });
  assert.equal((await store.get(entry)).data.Method, transfer.id);
  await business.do(commands.cancelEntry, { entry, reason: 'Wrong' });
});

test('An item added while the quotation is being sent never leaves a signed total that is not the sum', live, async () => {
  const { business, store } = await start();
  const { id: project } = await business.do(commands.createProject, { name: 'Sample house' });
  const item = { division: 'X', description: 'X', unit: 'lot', qty: 1, material: 100 };
  for (let round = 0; round < 5; round++) {
    const { id: estimate } = await business.do(commands.createEstimate, { project, vatRate: 0.12, items: [item] });
    await Promise.allSettled([business.do(commands.sendEstimate, { estimate }), ...Array.from({ length: 6 }, () => business.do(commands.addItems, { estimate, items: [item] }))]);
    const { state, data } = await store.get(estimate);
    if (state !== 'Sent') await business.do(commands.sendEstimate, { estimate });
    const items = await store.list('estimateItem', { where: { Estimate: estimate }, state: 'Listed' });
    assert.ok(items.length >= 1);
    const accepted = await store.batch([{ op: 'transition', id: estimate, transition: 'Accept', data: { DecidedOn: business.ctx.businessDate } }], { key: crypto.randomUUID() }).then(() => true, () => false);
    if (accepted) {
      assert.equal((await store.get(estimate)).data.Total, items.length * 112);
      return;
    }
    assert.notEqual(data.Total, items.length * 112, 'it is only refused when the total is off');
  }
});
