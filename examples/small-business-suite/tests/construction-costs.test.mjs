import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import { closeMonth } from '../web/parts/books/commands.mjs';
import { trialBalance } from '../web/parts/books/reports.mjs';
import * as commands from '../web/parts/construction/commands.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import { newBusiness, refusedByStore } from './books-helper.mjs';
import { hardware, signedProject } from './construction-helper.mjs';

const cement = { kind: 'Material', description: 'Cement', qty: 100, unit: 'bag', rate: 280, vatRate: 0.12, paidFrom: 'Payable' };
const balances = async (store) => Object.fromEntries((await trialBalance(store)).rows.map((row) => [row.code, row.debit - row.credit]));

test('Materials bought with VAT cost the project the price without it', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business);
  // 100 x 280.00 = 28,000.00 = 25,000.00 + VAT 3,000.00
  const bought = await business.do(commands.addCost, { project, workItem: items[0], ...cement, supplier: await hardware(business.store) });
  assert.deepEqual([bought.cost, bought.inputVat, bought.paid], [25000, 3000, 28000]);
  // 10 x 12.3456 = 123.46, no VAT
  const nails = { project, kind: 'Material', description: 'Nails', qty: 10, unit: 'kg', rate: 12.3456, paidFrom: 'Payable', supplier: await hardware(business.store), sourceKey: 'issue-1' };
  const issued = await business.do(commands.addCost, nails);
  assert.equal(issued.cost, 123.46);
  await assert.rejects(() => business.do(commands.addCost, nails), /already posted/);
  const held = await business.store.list('projectCost', { where: { SourceKey: 'issue-1' } });
  assert.equal(held.length, 1);
  await refusedByStore(business.store, [{ op: 'create', contentType: 'projectCost', id: crypto.randomUUID(), data: { Project: project, Kind: 'Material', BusinessDate: '2026-03-10', Period: '2026-03', Description: 'Nails', Unit: 'kg', Qty: 1, Rate: 1, PaidFrom: 'Payable', SourceKey: 'issue-1' } }], 409, /PostedOnce/);
});

test('A day of labour uses the rate in force that day, and no one works two days in one', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business);
  const { id: worker } = await business.do(commands.addWorker, { name: 'Pedro Ramos', trade: 'Mason', dayRate: 750, from: '2026-01-01' });
  await business.do(commands.setDayRate, { worker, dayRate: 800, from: '2026-03-12' });
  const day = (date, rows) => business.at(date).do(commands.addLabourDay, { project, rows });
  assert.equal((await day('2026-03-11', [{ worker, days: 0.5, workItem: items[0] }, { worker, days: 0.5, workItem: items[1] }])).cost, 750);
  assert.equal((await day('2026-03-12', [{ worker }])).cost, 800);
  await assert.rejects(() => day('2026-03-12', [{ worker, days: 0.5 }]), /more than one day/);
  // two hours of overtime: a quarter of a day at 800.00 x 1.25
  assert.equal((await day('2026-03-12', [{ worker, days: 0.25, rate: 1000, overtime: true }])).cost, 250);
  const { rows, total } = await reports.labourSummary(business.store, { project });
  assert.deepEqual(rows.map((row) => [row.name, row.days, row.overtime, row.wages]), [['Pedro Ramos', 2, 0.25, 1800]]);
  assert.equal(total, 1800);
});

test('Budget against actual by work item, with what belongs to no item apart', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business);
  await business.do(commands.addCost, { project, workItem: items[0], ...cement, supplier: await hardware(business.store) });
  await business.do(commands.addCost, { project, workItem: items[1], kind: 'Subcontract', description: 'Wall', rate: 60000, paidFrom: 'Bank' });
  await business.do(commands.addCost, { project, kind: 'Other', description: 'Permit', rate: 1500, paidFrom: 'Cash' });
  await business.do(commands.billProgress, { project, percents: [{ item: items[0], percent: 30 }, { item: items[1], percent: 50 }] });
  const report = await reports.budgetVsActual(business.store, { project });
  // A: budget 100 x 1,000 = 100,000; 30 percent = 30,000 earned, 25,000 spent. B: 50 x 2,000; 50 percent = 50,000 earned, 60,000 spent
  assert.deepEqual(report.rows.map((row) => [row.budget.total, row.earned, row.actual.total, row.variance, row.left]), [[100000, 30000, 25000, 5000, 75000], [100000, 50000, 60000, -10000, 40000]]);
  assert.deepEqual([report.rows[1].budget.Material, report.rows[1].budget.Labour, report.rows[1].actual.Subcontract], [60000, 40000, 60000]);
  assert.equal(report.unassigned.total, 1500);
  assert.deepEqual(report.totals, { budget: 200000, earned: 80000, actual: 86500, variance: -6500, left: 113500 });
  const summary = await reports.projectSummary(business.store, { project });
  // billed 0.30 x 112,000 + 0.50 x 112,000 = 89,600.00, 80,000.00 without VAT
  assert.deepEqual([summary.incomeSoFar, summary.cost, summary.marginSoFar, summary.percentBilled], [80000, 86500, -6500, 40]);
  assert.deepEqual((await reports.projectList(business.store)).rows.map((row) => row.marginSoFar), [-6500]);
});

test('A cost is reversed once, exactly, and the store refuses anything else', async () => {
  const business = await newBusiness();
  const { project } = await signedProject(business);
  const { id } = await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store) });
  const { Amount, InputVat, Cost, Paid, ...data } = (await business.store.get(id)).data;
  const reversal = (more) => [{ op: 'create', contentType: 'projectCost', id: crypto.randomUUID(), data: { ...data, Qty: -100, Reverses: id, ...more } }];
  await refusedByStore(business.store, reversal({ Qty: -99 }), 422, /exact opposite/);
  await refusedByStore(business.store, reversal({ PaidFrom: 'Cash' }), 422, /exact opposite/);
  await refusedByStore(business.store, reversal({ VatRate: 0 }), 422, /exact opposite/);
  await refusedByStore(business.store, reversal({ Reverses: undefined }), 422, /above zero/);
  await business.do(commands.reverseCost, { cost: id, reason: 'Wrong project' });
  await refusedByStore(business.store, reversal({}), 409, /ReversedOnce/);
  await assert.rejects(() => business.do(commands.reverseCost, { cost: id, reason: 'Again' }), /already reversed/);
  const ledger = await reports.costLedger(business.store, { project });
  assert.equal(ledger.rows.length, 2);
  assert.deepEqual(ledger.totals, { cost: 0, inputVat: 0, paid: 0 });
});

test('Posting the day again posts only what came late, or nothing', async () => {
  const business = await newBusiness();
  const { project } = await signedProject(business);
  await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store) });
  assert.equal((await business.do(commands.postDay, {})).posted, true);
  assert.equal((await business.do(commands.postDay, {})).posted, false);
  await business.at('2026-03-15').do(commands.addCost, { project, ...cement, supplier: await hardware(business.store), qty: 10, date: '2026-03-10' });
  assert.deepEqual((await reports.daysToPost(business.store)).rows, ['2026-03-10']);
  const { id } = await business.do(commands.postDay, { date: '2026-03-10' });
  // 10 x 280.00 = 2,800.00 = 2,500.00 + 300.00
  assert.deepEqual((await business.store.get(id)).data.Lines, [
    { Account: CODES.inputVat, Debit: 300, Credit: 0, Project: project }, { Account: CODES.payable, Debit: 0, Credit: 2800, Project: project },
    { Account: CODES.projectMaterials, Debit: 2500, Credit: 0, Project: project },
  ]);
  const held = await balances(business.store);
  assert.deepEqual([held[CODES.projectMaterials], held[CODES.inputVat], held[CODES.payable]], [27500, 3300, -30800]);
  assert.deepEqual((await reports.daysToPost(business.store)).rows, []);
});

test('A closed month takes no cost and no billing', async () => {
  const business = await newBusiness({ date: '2026-02-10' });
  const { project, items } = await signedProject(business);
  await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store) });
  await business.do(commands.postDay, {});
  await business.at('2026-03-05').do(closeMonth, { period: '2026-02' });
  await assert.rejects(async () => business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store), date: '2026-02-20' }), /2026-02 is closed/);
  await assert.rejects(() => business.do(commands.billProgress, { project, date: '2026-02-20', percents: [{ item: items[0], percent: 5 }] }), /2026-02 is closed/);
  const { Amount, InputVat, Cost, Paid, ...data } = (await business.store.list('projectCost'))[0].data;
  await refusedByStore(business.store, [{ op: 'create', contentType: 'projectCost', id: crypto.randomUUID(), data }], 422, /2026-02 is closed/);
  await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store) });
});

test('A site engineer posts costs but cannot sign, bill or read the ledger', async () => {
  const owner = await newBusiness();
  const { project } = await signedProject(owner);
  owner.store.user = { id: crypto.randomUUID(), name: 'Site', roles: ['Site engineer'] };
  await owner.do(commands.addCost, { project, ...cement, supplier: await hardware(owner.store) });
  await assert.rejects(() => owner.do(commands.billAdvance, { project }), /Forbidden/);
  assert.equal(owner.store.can('read', 'journal'), false);
  assert.equal(owner.store.can('transition', 'estimate', 'Accept'), false);
});

test('The store takes costs only for a signed project, its own work items and the right month', async () => {
  const business = await newBusiness();
  const { project } = await signedProject(business);
  const other = await signedProject(business);
  const { id: bidding } = await business.do(commands.createProject, { name: 'Not signed' });
  const step = (more) => [{ op: 'create', contentType: 'projectCost', id: crypto.randomUUID(), data: { Project: project, Kind: 'Other', BusinessDate: '2026-03-10', Period: '2026-03', Description: 'Raw', Qty: 1, Unit: 'lot', Rate: 5, VatRate: 0, PaidFrom: 'Cash', ...more } }];
  await refusedByStore(business.store, step({ Project: bidding }), 422, /no signed contract/);
  await refusedByStore(business.store, step({ WorkItem: other.items[0] }), 422, /of another project/);
  await refusedByStore(business.store, step({ Period: '2026-04' }), 422, /2026-04 does not hold the date/);
  await refusedByStore(business.store, step({ BusinessDate: '10/03/2026' }), 422, /dates|date written/);
  await business.store.batch(step({}));
});

test('What was posted is never edited, whoever asks', async () => {
  const business = await newBusiness();
  const { store } = business;
  const { project } = await signedProject(business);
  const { id: cost } = await business.do(commands.addCost, { project, ...cement, supplier: await hardware(business.store) });
  store.user = { ...store.user, roles: ['SuperAdmin'] };
  for (const id of [(await store.list('projectEntry'))[0].id, cost]) {
    const { data } = await store.get(id);
    await assert.rejects(() => store.update(id, { ...data, Description: 'Other' }), /not edited once saved/);
  }
});
