// The projects of a business that is not registered for VAT, and of one whose registration ends or starts during a job. Every figure is worked out by hand.
import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import { closeMonth } from '../web/parts/books/commands.mjs';
import { balanceSheet, trialBalance, vatSummary } from '../web/parts/books/reports.mjs';
import * as commands from '../web/parts/construction/commands.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import { newBusiness, refusedByStore } from './books-helper.mjs';
import { PLAIN_ITEMS, approvedVariation, hardware, rawProgress, signedProject } from './construction-helper.mjs';

const NEVER = [{ from: '2020-01-01', registered: false }];
const ENDS = [{ from: '2020-01-01' }, { from: '2026-03-11', registered: false }];
const STARTS = [{ from: '2020-01-01', registered: false }, { from: '2026-03-11' }];
const terms = { retentionRate: 0.1 };
const cement = { kind: 'Material', description: 'Cement', qty: 100, unit: 'bag', rate: 280, paidFrom: 'Payable' };
const settingsOf = async (store) => (await store.list('taxSetting')).sort((a, b) => a.data.EffectiveFrom.localeCompare(b.data.EffectiveFrom)).map(({ id }) => id);
const costOf = (project, date, more) => [{ op: 'create', contentType: 'projectCost', id: crypto.randomUUID(), data: { Project: project, Kind: 'Material', BusinessDate: date, Period: date.slice(0, 7), Description: 'Cement', Qty: 100, Unit: 'bag', Rate: 280, PaidFrom: 'Payable', PriceIncludesVat: true, VatRate: 0.12, ...more } }];
const all = (items, percent) => items.map((item) => ({ item, percent }));

async function balances(store) {
  const { rows } = await trialBalance(store);
  return Object.fromEntries(rows.map((row) => [row.code, Number(row.debit ?? 0) - Number(row.credit ?? 0)]));
}

test('Not registered, materials cost the project all that was paid, and a cost with VAT is refused by the command and by the server', async () => {
  const business = await newBusiness({ tax: NEVER });
  const { project } = await signedProject(business, { rates: {}, terms });
  const [setting] = await settingsOf(business.store);
  await assert.rejects(async () => business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store), vatRate: 0.12 }), /not registered for VAT/);
  for (const TaxSetting of [undefined, setting]) await refusedByStore(business.store, costOf(project, '2026-03-10', { TaxSetting }), 422, /not registered for VAT/);
  // 100 x 280.00 = 28,000.00, all of it cost.
  assert.deepEqual(await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store), priceIncludesVat: true }), { warnings: [], id: (await business.store.list('projectCost'))[0].id, cost: 28000, inputVat: 0, paid: 28000 });
});

test('Not registered, a quotation, a billing, the books of the day and the closed month hold no VAT', async () => {
  const business = await newBusiness({ date: '2026-02-10', tax: NEVER });
  // 100 x 1,000.00 + 50 x 2,000.00 = 200,000.00.
  const { project, items, estimate } = await signedProject(business, { rates: {}, terms });
  assert.equal((await reports.quotation(business.store, { estimate })).total, 200000);
  await refusedByStore(business.store, [{ op: 'create', contentType: 'estimate', id: crypto.randomUUID(), data: { Key: 'x', Project: project, Kind: 'Contract', Version: 9, Title: 'X', EstimateDate: '2026-02-10', OverheadRate: 0, ContingencyRate: 0, ProfitRate: 0, VatRate: 0.12, ContractOf: project } }], 422, /not registered for VAT/);
  const billing = await business.do(commands.billProgress, { project, percents: all(items, 50) });
  // Half is 100,000.00, less a tenth of retention: 90,000.00 to pay.
  assert.deepEqual([billing.gross, billing.vat, billing.netBilled], [100000, 0, 90000]);
  await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store) });
  await business.do(commands.postDay);
  const held = await balances(business.store);
  assert.deepEqual([held[CODES.projectIncome], held[CODES.outputVat] ?? 0, held[CODES.projectMaterials], held[CODES.inputVat] ?? 0, held[CODES.payable]], [-100000, 0, 28000, 0, -28000]);
  business.at('2026-03-01');
  await business.do(closeMonth, { period: '2026-02' });
  const sheet = await balanceSheet(business.store, { to: '2026-02-28' });
  // Owed by the client 90,000.00 and held back 10,000.00. Owed to the supplier 28,000.00, so 72,000.00 was earned.
  assert.deepEqual([sheet.assets.total, sheet.liabilities.total, sheet.currentEarnings, sheet.balanced], [100000, 28000, 72000, true]);
  assert.equal((await vatSummary(business.store, { from: '2026-02-01', to: '2026-02-28' })).registered, 'No');
});

test('The registration ends on 11 March: what came before keeps its VAT, and later billings and costs of the same contract have none', async () => {
  const business = await newBusiness({ tax: ENDS });
  const { store } = business;
  const { project, items, estimate, tax } = await signedProject(business, { terms });
  // Half of 224,000.00 is 112,000.00: 100,000.00 of income and 12,000.00 of VAT. Cement 28,000.00 is 25,000.00 and 3,000.00 of VAT.
  const first = await business.do(commands.billProgress, { project, percents: all(items, 50) });
  assert.deepEqual([first.gross, first.vat], [112000, 12000]);
  const bought = await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store), vatRate: 0.12 });
  await business.do(commands.postDay);

  business.at('2026-03-11');
  const [a, b] = items;
  await refusedByStore(store, [rawProgress(project, 3, estimate, [[a, 112000, 100], [b, 112000, 100]], 112000, { BusinessDate: '2026-03-11' })], 422, /VAT rate must be the one of the contract/);
  await refusedByStore(store, costOf(project, '2026-03-11', { TaxSetting: tax }), 422, /not registered for VAT/);
  const second = await business.do(commands.billProgress, { project, percents: all(items, 75) });
  assert.deepEqual([second.gross, second.vat, second.netBilled], [56000, 0, 50400]);
  // A variation of 10 x 1,000.00 is priced without VAT, so the contract becomes 234,000.00.
  await approvedVariation(business, project, [{ ...PLAIN_ITEMS[0], qty: 10 }]);
  assert.equal((await reports.projectSummary(store, { project })).position.contract, 234000);
  assert.equal((await business.do(commands.postDay, { date: '2026-03-10' })).posted, false);
  await business.do(commands.postDay);
  let held = await balances(store);
  assert.deepEqual([held[CODES.projectIncome], held[CODES.outputVat], held[CODES.projectMaterials], held[CODES.inputVat]], [-156000, -12000, 25000, 3000]);

  // Taking back the cost of 10 March takes back its VAT as well.
  await business.at('2026-03-12').do(commands.reverseCost, { cost: bought.id, reason: 'Sent back' });
  await business.do(commands.cancelEntry, { entry: second.id, reason: 'Wrong' });
  await business.do(commands.cancelEntry, { entry: first.id, reason: 'Wrong' });
  await business.do(commands.postDay);
  held = await balances(store);
  assert.deepEqual([held[CODES.projectIncome] ?? 0, held[CODES.outputVat] ?? 0, held[CODES.projectMaterials] ?? 0, held[CODES.inputVat] ?? 0], [0, 0, 0, 0]);
});

test('The registration starts on 11 March: a contract signed before it is billed as it was signed, and new costs and quotations have VAT', async () => {
  const business = await newBusiness({ tax: STARTS });
  const { project, items } = await signedProject(business, { rates: {}, terms });
  business.at('2026-03-11');
  const billing = await business.do(commands.billProgress, { project, percents: all(items, 50) });
  assert.deepEqual([billing.gross, billing.vat], [100000, 0]);
  assert.equal((await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store), vatRate: 0.12 })).inputVat, 3000);
  const { id: bid } = await business.do(commands.createProject, { name: 'Another house', customer: { LastName: 'Dela Cruz', FirstName: 'Juan' } });
  // 100 x 1,120.00 + 50 x 2,240.00 = 224,000.00.
  assert.equal((await business.do(commands.createEstimate, { project: bid, items: PLAIN_ITEMS })).total, 224000);
});

test('A new version of a quotation has the VAT of its own date', async () => {
  const business = await newBusiness({ tax: ENDS });
  const { id: project } = await business.do(commands.createProject, { name: 'Sample house', customer: { LastName: 'Dela Cruz', FirstName: 'Juan' } });
  const old = await business.do(commands.createEstimate, { project, items: PLAIN_ITEMS });
  assert.equal(old.total, 224000);
  business.at('2026-03-11');
  assert.equal((await business.do(commands.reviseEstimate, { estimate: old.id })).total, 200000);
  assert.equal((await reports.quotation(business.store, { estimate: old.id })).vatRate, 0.12);
});

test('A project day that was entered before the setting changed can still be posted', async () => {
  const business = await newBusiness({ tax: ENDS });
  const { project } = await signedProject(business, { terms });
  await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store), vatRate: 0.12 });
  await business.at('2026-03-15').do(commands.postDay, { date: '2026-03-10' });
  assert.equal((await balances(business.store))[CODES.inputVat], 3000);
});
