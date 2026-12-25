import test from 'node:test';
import assert from 'node:assert/strict';
import * as commands from '../web/parts/construction/commands.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import { changeRates } from '../web/parts/construction/screens/estimate-steps.mjs';
import { newBusiness, refusedByStore } from './books-helper.mjs';
import { signedProject } from './construction-helper.mjs';

const CONCRETE = {
  code: 'CONC', name: 'Structural concrete', division: 'Concrete works', unit: 'cu m', output: 4, minorTools: 0.1,
  materials: [{ name: 'Cement', unit: 'bag', qty: 9, rate: 260 }, { name: 'Sand', unit: 'cu m', qty: 0.5, rate: 1200 }, { name: 'Gravel', unit: 'cu m', qty: 1, waste: 5, rate: 1400 }],
  labour: [{ name: 'Mason', unit: 'day', qty: 1, rate: 800 }, { name: 'Helper', unit: 'day', qty: 4, rate: 600 }],
  equipment: [{ name: 'Mixer', unit: 'day', qty: 1, rate: 1500 }],
};

async function draft(rates, more = {}) {
  const business = await newBusiness();
  const { id: unitCost } = await business.do(commands.saveUnitCost, CONCRETE);
  const { id: project } = await business.do(commands.createProject, { name: 'Sample house' });
  const estimate = await business.do(commands.createEstimate, { project, ...rates, items: [{ division: 'Concrete works', description: 'Footing', unit: 'cu m', qty: 12.5, unitCost, ...more }] });
  return { business, project, unitCost, estimate };
}

test('A build-up adds materials for one unit, and the crew by what it finishes', async () => {
  const business = await newBusiness();
  const { id, revision, directCost } = await business.do(commands.saveUnitCost, CONCRETE);
  const { data } = await business.store.get(id);
  // 9 x 260 = 2,340.00; 0.5 x 1,200 = 600.00; 1 x 1.05 x 1,400 = 1,470.00
  assert.equal(data.MaterialCost, 4410);
  // (1 x 800 + 4 x 600) / 4 = 800.00
  assert.equal(data.LabourCost, 800);
  // 1,500 / 4 = 375.00, and minor tools 10 percent of 800.00 = 80.00
  assert.equal(data.EquipmentCost, 455);
  assert.equal(data.DirectCost, 5665);
  assert.deepEqual([revision, directCost], [1, 5665]);
});

test('A new revision takes the place of the old one, which stays as it was', async () => {
  const business = await newBusiness();
  const first = await business.do(commands.saveUnitCost, CONCRETE);
  const second = await business.do(commands.saveUnitCost, { ...CONCRETE, materials: [{ name: 'Ready mix', unit: 'cu m', qty: 1.05, rate: 5200 }] });
  assert.equal(second.revision, 2);
  assert.equal((await business.store.get(first.id)).state, 'Superseded');
  assert.equal((await business.store.get(first.id)).data.MaterialCost, 4410);
  assert.deepEqual((await reports.unitCostList(business.store)).rows.map((row) => [row.revision, row.material]), [[2, 5460]]);
  assert.equal((await reports.unitCostList(business.store, { all: true })).rows.length, 2);
});

test('The store refuses a build-up whose amounts or sums were made up', async () => {
  const { store } = await newBusiness();
  const line = { Name: 'Cement', Unit: 'bag', Qty: 9, Rate: 260, Amount: 2340 };
  const step = (data) => ({ op: 'create', contentType: 'unitCost', id: crypto.randomUUID(), data: { Code: 'X', Revision: 1, Name: 'X', Unit: 'cu m', Output: 1, Materials: [line], MaterialCost: 2340, LabourCost: 0, EquipmentCost: 0, ...data } });
  await refusedByStore(store, [step({ Materials: [{ ...line, Amount: 2000 }], MaterialCost: 2000 })], 422, /Cement: the amount must be quantity times rate, 2340/);
  await refusedByStore(store, [step({ MaterialCost: 2000 })], 422, /not the sum of its lines/);
  await store.batch([step({})]);
});

test('Every percentage on the direct cost: each step is rounded to the centavo', async () => {
  const { business, estimate } = await draft({ overheadRate: 0.08, contingencyRate: 0.03, profitRate: 0.1, vatRate: 0.12 });
  const { data } = await business.store.get(estimate.items[0]);
  assert.equal(data.UnitDirect, 5665);
  assert.equal(data.UnitOverhead, 453.2, '5,665.00 x 0.08');
  assert.equal(data.UnitContingency, 169.95, '5,665.00 x 0.03');
  assert.equal(data.UnitProfit, 566.5, '5,665.00 x 0.10');
  assert.equal(data.UnitVat, 822.56, '(5,665.00 + 453.20 + 169.95 + 566.50) x 0.12 = 822.558');
  assert.equal(data.UnitPrice, 7677.21);
  assert.equal(data.Amount, 95965.13, '12.5 x 7,677.21 = 95,965.125');
  assert.equal(data.Budget, 70812.5, '12.5 x (4,410 + 800 + 455)');
  assert.equal(estimate.total, 95965.13);
});

test('Each percentage on the running total gives a higher price', async () => {
  const { business, estimate } = await draft({ overheadRate: 0.08, contingencyRate: 0.03, profitRate: 0.1, vatRate: 0.12, stacked: true });
  const { data } = await business.store.get(estimate.items[0]);
  assert.equal(data.UnitContingency, 183.55, '(5,665.00 + 453.20) x 0.03 = 183.546');
  assert.equal(data.UnitProfit, 630.18, '(5,665.00 + 453.20 + 183.55) x 0.10 = 630.175');
  assert.equal(data.UnitVat, 831.83, '6,931.93 x 0.12 = 831.8316');
  assert.equal(data.UnitPrice, 7763.76);
});

test('The estimate sheet shows the parts of the total and the centavos between them, the quotation shows no cost', async () => {
  const { business, estimate } = await draft({ overheadRate: 0.08, contingencyRate: 0.03, profitRate: 0.1, vatRate: 0.12 });
  const sheet = await reports.estimateSheet(business.store, { estimate: estimate.id });
  // 70,812.50 + 5,665.00 + 2,124.38 (2,124.375) + 7,081.25 = 85,683.13, and 12% of it is 10,281.98; the client pays 12.5 x 7,677.21 = 95,965.13
  assert.deepEqual(sheet.totals, { direct: 70812.5, overhead: 5665, contingency: 2124.38, profit: 7081.25, vat: 10281.98, rounding: 0.02, total: 95965.13 });
  assert.deepEqual(sheet.divisions.map((division) => [division.name, division.direct, division.amount]), [['Concrete works', 70812.5, 95965.13]]);
  const quote = await reports.quotation(business.store, { estimate: estimate.id });
  assert.equal(quote.total, 95965.13);
  assert.doesNotMatch(JSON.stringify(quote), /direct|material|profit/i);
});

test('A sent quotation is fixed; a new version copies its items, and one contract is signed', async () => {
  const { business, project, estimate } = await draft({ profitRate: 0.1, vatRate: 0.12 });
  await business.do(commands.saveUnitCost, { ...CONCRETE, labour: [{ name: 'Mason', unit: 'day', qty: 5, rate: 800 }] });
  await business.do(commands.sendEstimate, { estimate: estimate.id });
  await assert.rejects(() => business.do(commands.addItems, { estimate: estimate.id, items: [{ division: 'X', description: 'Y', unit: 'lot', qty: 1, material: 5 }] }), /already sent/);
  const held = await business.store.get(estimate.items[0]);
  const { Number, UnitDirect, UnitOverhead, UnitContingency, UnitProfit, UnitVat, UnitPrice, Amount, BudgetMaterial, BudgetLabour, BudgetEquipment, BudgetSubcontract, Budget, ...copy } = held.data;
  await refusedByStore(business.store, [{ op: 'create', contentType: 'estimateItem', id: crypto.randomUUID(), data: copy }], 422, /already sent/);

  const second = await business.do(commands.reviseEstimate, { estimate: estimate.id, profitRate: 0.05 });
  // 5,665.00 + 283.25 = 5,948.25; VAT 713.79; price 6,662.04; 12.5 x = 83,275.50
  assert.deepEqual([second.version, second.total], [2, 83275.5]);
  const third = await business.do(commands.reviseEstimate, { estimate: second.id, refreshCosts: true });
  // labour is now 5 x 800 / 4 = 1,000.00, so direct is 4,410 + 1,000 + 375 + 100 = 5,885.00
  assert.equal((await business.store.get(third.items[0])).data.UnitDirect, 5885);
  await business.do(commands.sendEstimate, { estimate: second.id });
  assert.equal((await business.store.get(estimate.id)).state, 'Superseded');
  await assert.rejects(() => business.do(commands.acceptEstimate, { estimate: estimate.id }), /Send this estimate/);
  await business.do(commands.acceptEstimate, { estimate: second.id });
  assert.equal((await business.store.get(project)).state, 'Ongoing');
  assert.deepEqual((await reports.estimateList(business.store, { project })).rows.map((row) => [row.version, row.state]), [[1, 'Superseded'], [2, 'Accepted'], [3, 'Draft']]);
  await assert.rejects(() => business.do(commands.createEstimate, { project, items: [] }), /variation orders/);
});

test('The store refuses a total that is not the sum of the items, and a second contract', async () => {
  const { business, estimate } = await draft({ vatRate: 0.12 });
  await refusedByStore(business.store, [{ op: 'transition', id: estimate.id, transition: 'Send', data: { Total: 1 } }], 422, /items add up to/);
  const signed = await signedProject(business);
  const again = await business.store.get(signed.estimate);
  const { Number, Total, DecidedOn, ...copy } = again.data;
  const id = crypto.randomUUID();
  const item = { Estimate: id, Project: signed.project, ItemNo: '1', Division: 'X', Description: 'X', Unit: 'lot', Qty: 1, UnitMaterial: 100, UnitLabour: 0, UnitEquipment: 0, OverheadRate: 0, ContingencyRate: 0, ProfitRate: 0, VatRate: 0.12, Stacked: false };
  await refusedByStore(business.store, [
    { op: 'create', contentType: 'estimate', id, data: { ...copy, Key: id, Version: 9 } }, { op: 'create', contentType: 'estimateItem', id: crypto.randomUUID(), data: item },
    { op: 'transition', id, transition: 'Send', data: { Total: 112 } }, { op: 'transition', id, transition: 'Accept', data: { DecidedOn: '2026-03-10' } },
  ], 409, /OneContract/);
});

test('A hundred items go in more than one step', async () => {
  const { business, estimate } = await draft({ vatRate: 0.12 });
  const many = Array.from({ length: 98 }, (_, index) => ({ division: 'Finishes', description: `Item ${index}`, unit: 'lot', qty: 1, material: 100 }));
  const { items } = await business.do(commands.addItems, { estimate: estimate.id, items: many });
  assert.equal(items.length, 98);
  await assert.rejects(() => business.do(commands.addItems, { estimate: estimate.id, items: [...many, ...many] }), /about ninety/);
  await business.do(commands.removeItem, { item: items[0] });
  const sheet = await reports.estimateSheet(business.store, { estimate: estimate.id });
  assert.equal(sheet.divisions.find((division) => division.name === 'Finishes').amount, 97 * 112);
});

test('The store keeps an estimate whole when the commands are skipped', async () => {
  const { business, project, estimate } = await draft({ overheadRate: 0.08, vatRate: 0.12 });
  const { store } = business;
  const item = { Estimate: estimate.id, Project: project, ItemNo: '9', Division: 'X', Description: 'X', Unit: 'lot', Qty: 1, UnitMaterial: 100, UnitLabour: 0, UnitEquipment: 0, OverheadRate: 0.08, ContingencyRate: 0, ProfitRate: 0, VatRate: 0.12, Stacked: false };
  const add = (more) => [{ op: 'create', contentType: 'estimateItem', id: crypto.randomUUID(), data: { ...item, ...more } }];
  await refusedByStore(store, add({ OverheadRate: 0 }), 422, /rates of its estimate/);
  await refusedByStore(store, add({ Stacked: true }), 422, /rates of its estimate/);

  const empty = await business.do(commands.createEstimate, { project, items: [] });
  await refusedByStore(store, [{ op: 'transition', id: empty.id, transition: 'Send', data: { Total: 0 } }], 422, /at least one work item/);
  await business.do(commands.sendEstimate, { estimate: estimate.id });
  await refusedByStore(store, [{ op: 'transition', id: estimate.items[0], transition: 'Remove' }], 422, /already sent/);

  const copy = (await store.get(estimate.id)).data;
  const { Number: _, Total, ...fields } = copy;
  await refusedByStore(store, [{ op: 'create', contentType: 'estimate', id: crypto.randomUUID(), data: { ...fields, Key: crypto.randomUUID(), Version: 9, ContractOf: undefined } }], 422, /names its project/);
  await refusedByStore(store, [{ op: 'create', contentType: 'unitCost', id: crypto.randomUUID(), data: { Code: 'X', Revision: 1, Name: 'X', Unit: 'lot', Output: 0, MaterialCost: 0, LabourCost: 0, EquipmentCost: 0 } }], 422, /above zero/);
});

/** A quotation of many work items, put in as a person can: ninety at a time. */
async function longQuotation(count) {
  const business = await newBusiness();
  const { id: unitCost } = await business.do(commands.saveUnitCost, CONCRETE);
  const { id: project } = await business.do(commands.createProject, { name: 'Sample building' });
  const item = (n) => ({ division: `Floor ${n % 5}`, description: `Work ${n}`, unit: 'cu m', qty: n, ...(n % 2 ? { material: 100 } : { unitCost }) });
  const items = Array.from({ length: count }, (_, index) => item(index + 1));
  const { id } = await business.do(commands.createEstimate, { project, vatRate: 0.12, items: items.slice(0, 90) });
  for (let at = 90; at < count; at += 90) await business.do(commands.addItems, { estimate: id, items: items.slice(at, at + 90) });
  return { business, project, id };
}

const listed = async ({ store }, estimate) => (await store.list('estimateItem', { where: { Estimate: estimate }, state: 'Listed' })).map((entry) => entry.data).sort((a, b) => a.Sort - b.Sort);

test('A new version of 400 work items comes in over several steps and cannot be used until the last one is in', async () => {
  const { business, id } = await longQuotation(400);
  const { total } = await business.do(commands.sendEstimate, { estimate: id });
  await business.do(commands.saveUnitCost, { ...CONCRETE, labour: [{ name: 'Mason', unit: 'day', qty: 1, rate: 1200 }] });
  const made = await business.do(commands.reviseEstimate, { estimate: id, refreshCosts: true });
  assert.equal(made.left, 360);
  const part = await business.do(commands.copyItems, { estimate: made.id });
  assert.deepEqual([part.count, part.left], [400, 320]);
  const [one] = await business.store.list('estimateItem', { where: { Estimate: made.id } });
  for (const [command, input] of [[commands.sendEstimate, { estimate: made.id }], [commands.addItems, { estimate: made.id, items: [{ division: 'A', description: 'B', unit: 'lot', qty: 1, material: 1 }] }], [commands.removeItem, { item: one.id }], [commands.reviseEstimate, { estimate: made.id }]]) {
    await assert.rejects(() => business.do(command, input), /Only 80 of the 400 work items are in this quotation/);
  }
  for (let left = 320; left > 0;) ({ left } = await business.do(commands.copyItems, { estimate: made.id }));
  const [before, after] = [await listed(business, id), await listed(business, made.id)];
  assert.equal(after.length, 400);
  const plain = (row) => [row.Sort, row.ItemNo, row.Division, row.Description, row.Qty, row.UnitMaterial];
  assert.deepEqual(after.map(plain), before.map(plain));
  assert.deepEqual([before[1].UnitLabour, after[1].UnitLabour, after[399].UnitLabour], [800, 300, 300], 'the build-ups of today: 1,200 a day for 4 cu m');
  assert.deepEqual(await business.do(commands.copyItems, { estimate: made.id }), { id: made.id, count: 400, left: 0 });
  await business.do(commands.removeItem, { item: (await business.store.list('estimateItem', { where: { Estimate: made.id } }))[0].id });
  const sent = await business.do(commands.sendEstimate, { estimate: made.id });
  assert.ok(sent.total < total);
});

test('The percentages of 400 work items change in several steps, from the draft that was set aside', async () => {
  const { business, id } = await longQuotation(400);
  const made = await business.do(changeRates, { estimate: id, profitRate: 0.25 });
  assert.equal(made.left, 360);
  assert.equal((await business.store.get(id)).state, 'Superseded');
  for (let { left } = made; left > 0;) ({ left } = await business.do(commands.copyItems, { estimate: made.id }));
  const rows = await listed(business, made.id);
  assert.equal(rows.length, 400);
  assert.ok(rows.every((row) => row.ProfitRate === 0.25));
  // Work 1: 1 x (100.00 + 25.00) x 1.12
  assert.equal(rows[0].Amount, 140);
  assert.equal((await business.store.get(made.id)).data.VatRate, 0.12);
});

test('Two people who copy the same draft at once put no work item in twice', async () => {
  const { business, id } = await longQuotation(200);
  await business.do(commands.sendEstimate, { estimate: id });
  const made = await business.do(commands.reviseEstimate, { estimate: id });
  const { steps } = await commands.copyItems(business.store, { estimate: made.id }, business.ctx);
  assert.equal(steps.length, 40);
  await business.do(commands.copyItems, { estimate: made.id });
  await refusedByStore(business.store, steps, 409, /already in use/);
  for (let left = 120; left > 0;) ({ left } = await business.do(commands.copyItems, { estimate: made.id }));
  assert.deepEqual((await listed(business, made.id)).map((row) => row.Sort), Array.from({ length: 200 }, (_, index) => index + 1));
});

test('Each step from cost to price is the percentage it says of the amounts above it, and the price the client was given stays', async () => {
  const { business, project } = await draft();
  // One unit: 33.33 and 12% of it, 4.00 (3.9996), make 37.33. A thousand of them: 37,330.00.
  const plain = await business.do(commands.createEstimate, { project, vatRate: 0.12, items: [{ division: 'Site works', description: 'Fill', unit: 'cu m', qty: 1000, material: 33.33 }] });
  const { totals } = await reports.estimateSheet(business.store, { estimate: plain.id });
  assert.deepEqual([totals.direct, totals.vat, totals.rounding, totals.total], [33330, 3999.6, 0.4, 37330]);
  assert.equal((await reports.quotation(business.store, { estimate: plain.id })).total, 37330);
  // Each percentage on what is above it: 33,330.00, then 8% 2,666.40, then 3% of 35,996.40 is 1,079.89, then 10% of 37,076.29 is 3,707.63, then 12% of 40,783.92 is 4,894.07.
  const stacked = await business.do(commands.createEstimate, { project, vatRate: 0.12, overheadRate: 0.08, contingencyRate: 0.03, profitRate: 0.1, stacked: true, items: [{ division: 'Site works', description: 'Fill', unit: 'cu m', qty: 1000, material: 33.33 }] });
  const all = (await reports.estimateSheet(business.store, { estimate: stacked.id })).totals;
  assert.deepEqual([all.direct, all.overhead, all.contingency, all.profit, all.vat], [33330, 2666.4, 1079.89, 3707.63, 4894.07]);
  // One unit: 33.33, 2.67, 1.08, 3.71, 4.89 make 45.68, so the client reads 45,680.00, and 45,677.99 is above it.
  assert.deepEqual([all.rounding, all.total], [2.01, 45680]);
});
