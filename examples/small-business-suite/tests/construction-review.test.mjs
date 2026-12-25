// Money taken back in the drawer it went through, dates that are not ahead, VAT inside a price, and whose cost it is to take back.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as commands from '../web/parts/construction/commands.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { trialBalance } from '../web/parts/books/reports.mjs';
import { drawerFigures } from '../web/parts/shared/drawer.mjs';
import { inTurn } from '../web/parts/shared/turns.mjs';
import { newBusiness, refusedByStore } from './books-helper.mjs';
import { PLAIN_ITEMS, hardware, rawEntry, signedProject } from './construction-helper.mjs';
import { DAY, openShop } from './pos-helper.mjs';

const create = (contentType, data) => ({ op: 'create', contentType, id: crypto.randomUUID(), data });
const cash = (rate, more) => ({ kind: 'Other', description: 'Permit', rate, paidFrom: 'Cash', ...more });
const COMPUTED = ['Number', 'Amount', 'InputVat', 'Cost', 'Paid', 'Shift', 'EnteredBy', 'Approval', 'ApprovedBy', 'StockMove'];
const opposite = (data, more) => ({ ...Object.fromEntries(Object.entries(data).filter(([name]) => !COMPUTED.includes(name))), Qty: -data.Qty, ...more });

/** A shop with projects. The shift of the cashier is open with 1,000.00, and an advance is billed on the project. */
async function withDrawer() {
  const shop = await openShop({ packageName: 'full', goods: { nails: { price: 20, cost: 12.5, opening: 40 } } });
  shop.as('owner');
  const shift = shop.shift;
  shop.shift = null;
  const { project } = await signedProject({ store: shop.store, do: (command, input) => shop.run(command, input) });
  const does = (command, input) => shop.run(command, { project, ...input });
  const { id: advance } = await does(commands.billAdvance);
  const inDrawer = async (id) => (await drawerFigures(shop.store, { id, ...(await shop.entry(id)) })).expected.cash;
  const seq = async () => (await shop.store.list('projectEntry', { where: { Project: project } })).length + 1;
  const rawCancel = async (of, Shift) => rawEntry(project, await seq(), { Kind: 'Cancel', Cancels: of, Collected: -5000, MethodKind: 'Cash', Pays: advance, ...(Shift && { Shift }) }, DAY);
  const turned = (shift, steps) => inTurn({ id: () => crypto.randomUUID() }, { shifts: [shift] }, steps);
  return { shop, project, does, shift, inDrawer, rawCancel, turned };
}

test('A cancelled collection comes out of the drawer it went into, and out of none when it went into none', async () => {
  // Opening 1,000. A payment of 5,000 that named no drawer is not taken out of one: 1,000 stays, not -4,000.
  const { shop, does, shift, inDrawer, rawCancel, turned } = await withDrawer();
  const loose = await does(commands.collect, { amount: 5000, method: 'Cash' });
  await refusedByStore(shop.store, turned(shift, [await rawCancel(loose.id, shift)]), 422, /did not go through a drawer/);
  shop.shift = shift;
  await does(commands.cancelEntry, { entry: loose.id, reason: 'Twice' });
  assert.equal(await inDrawer(shift), 1000);

  const held = await does(commands.collect, { amount: 5000, method: 'Cash' });
  assert.equal(await inDrawer(shift), 6000);
  await refusedByStore(shop.store, [await rawCancel(held.id)], 422, /drawer that is still open/);
  await does(commands.cancelEntry, { entry: held.id, reason: 'Twice' });
  assert.equal(await inDrawer(shift), 1000);
});

test('A cost taken back goes into the drawer it came out of, and into none when it came out of none', async () => {
  const { shop, does, shift, inDrawer, turned } = await withDrawer();
  const reversal = async (id, Shift) => {
    const { data } = await shop.store.get(id);
    const ClerkTurn = (await shop.store.list('projectCost', { where: { ClerkDay: data.ClerkDay } })).length + 1;
    return create('projectCost', opposite(data, { Reverses: id, ClerkTurn, ...(Shift && { Shift }) }));
  };
  const loose = await does(commands.addCost, cash(300));
  await refusedByStore(shop.store, turned(shift, [await reversal(loose.id, shift)]), 422, /did not go through a drawer/);
  shop.shift = shift;
  await does(commands.reverseCost, { cost: loose.id, reason: 'Wrong' });
  assert.equal(await inDrawer(shift), 1000);
  const held = await does(commands.addCost, cash(300));
  assert.equal(await inDrawer(shift), 700);
  await refusedByStore(shop.store, [await reversal(held.id)], 422, /drawer that is still open/);
  await does(commands.reverseCost, { cost: held.id, reason: 'Wrong' });
  assert.equal(await inDrawer(shift), 1000);
});

test('Cash of a shift that is closed is taken back out of a drawer that is open now, whose report shows it', async () => {
  // The first shift closes on 1,000 + 5,000 - 300 = 5,700. The next opens with 5,700; 5,000 goes back to the client and the 300 comes in: 1,000.
  const { shop, does, shift, inDrawer, rawCancel } = await withDrawer();
  shop.shift = shift;
  const paid = await does(commands.collect, { amount: 5000, method: 'Cash' });
  const cost = await does(commands.addCost, cash(300));
  await shop.run(till.closeShift, { shift, counted: { cash: 5700 } });
  shop.shift = null;
  await assert.rejects(() => does(commands.cancelEntry, { entry: paid.id, reason: 'Twice' }), /shift is closed.*Open a shift first/);
  await assert.rejects(() => does(commands.reverseCost, { cost: cost.id, reason: 'Wrong' }), /shift is closed.*Open a shift first/);
  await refusedByStore(shop.store, [await rawCancel(paid.id)], 422, /shift of this cash is closed.*Open a shift first/);
  shop.as('cashier');
  await shop.open(5700);
  shop.as('owner');
  const next = shop.shift;
  await does(commands.cancelEntry, { entry: paid.id, reason: 'Twice' });
  await does(commands.reverseCost, { cost: cost.id, reason: 'Wrong' });
  assert.equal(await inDrawer(next), 1000);
  assert.equal(await inDrawer(shift), 5700);
  await shop.run(till.closeShift, { shift: next, counted: { cash: 1000 } });
  assert.deepEqual([(await shop.entry(next)).ExpectedCash, (await shop.entry(shift)).ExpectedCash], [1000, 5700]);
});

const AHEAD = /in the future/;
/** The command says it before anything is sent. */
const asked = { name: 'CommandError', message: /in the future|still to come/ };

test('Nothing between the contractor and the client is dated in the future or on a day that does not exist', async () => {
  const business = await newBusiness();
  const { store } = business;
  const { project, items } = await signedProject(business, { terms: { retentionRate: 0.1, advanceRate: 0.5 } });
  const does = (command, input) => business.do(command, { project, ...input });
  business.at('2026-03-12');
  const percents = [{ item: items[0], percent: 100 }];
  for (const date of ['2026-03-13', '2062-03-12']) {
    await assert.rejects(() => does(commands.billAdvance, { date }), asked);
    await assert.rejects(() => does(commands.billProgress, { date, percents }), asked);
  }
  const { id: advance } = await does(commands.billAdvance);
  await does(commands.billProgress, { percents });
  await assert.rejects(() => does(commands.collect, { date: '2062-03-12', amount: 100, method: 'Cheque' }), asked);
  await refusedByStore(store, [rawEntry(project, 4, { Kind: 'Collection', Pays: advance, Collected: 100, MethodKind: 'Cheque' }, '2062-03-12')], 422, AHEAD);
  await refusedByStore(store, [rawEntry(project, 4, { Kind: 'Collection', Pays: advance, Collected: 100, MethodKind: 'Cheque' }, '2026-02-31')], 422, /written year-month-day/);
  await assert.rejects(() => does(commands.completeProject, { date: '2062-03-12' }), asked);
  await refusedByStore(store, [{ op: 'transition', id: project, transition: 'Complete', data: { CompletedOn: '2062-03-12' } }], 422, AHEAD);
  await does(commands.collect, { amount: 100, method: 'Cheque', date: '2026-03-12' });
  await does(commands.completeProject, { date: '2026-03-12' });
  await assert.rejects(() => does(commands.releaseRetention, { date: '2062-03-12' }), asked);
});

test('Money is not given back to a client on a day that is still to come', async () => {
  // Contract 224,000 with half in advance; 80 x 1,120 comes off, so 22,400 is too much once the rest is billed.
  const business = await newBusiness();
  const { project, items: [fill] } = await signedProject(business, { terms: { retentionRate: 0.1, advanceRate: 0.5 } });
  const does = (command, input) => business.do(command, { project, ...input });
  await does(commands.billAdvance);
  await does(commands.billProgress, { percents: [{ item: fill, percent: 100 }] });
  await does(commands.collect, { amount: 156800, method: 'BankTransfer' });
  const { id: less } = await does(commands.createEstimate, { kind: 'Variation', items: [{ ...PLAIN_ITEMS[0], itemNo: 'C', qty: -80 }] });
  await business.do(commands.sendEstimate, { estimate: less });
  await business.do(commands.acceptEstimate, { estimate: less });
  await assert.rejects(() => does(commands.giveBack, { method: 'BankTransfer', date: '2062-03-10' }), asked);
  assert.ok((await does(commands.giveBack, { method: 'BankTransfer' })).paid > 0);
});

test('A quotation, extra work and the contract are not dated in the future, and a quotation may still be good until later', async () => {
  const business = await newBusiness();
  const { store } = business;
  const { id: project } = await business.do(commands.createProject, { name: 'House', startDate: '2026-05-01', targetDate: '2026-12-01' });
  const quoted = { project, items: PLAIN_ITEMS, vatRate: 0.12 };
  await assert.rejects(() => business.do(commands.createEstimate, { ...quoted, date: '2062-03-10' }), asked);
  const { id: estimate } = await business.do(commands.createEstimate, { ...quoted, validUntil: '2026-06-30' });
  const { data } = await store.get(estimate);
  await refusedByStore(store, [create('estimate', { ...data, Number: undefined, Version: 2, EstimateDate: '2062-03-10' })], 422, AHEAD);
  await business.do(commands.sendEstimate, { estimate });
  await assert.rejects(() => business.do(commands.acceptEstimate, { estimate, date: '2062-03-10' }), asked);
  await refusedByStore(store, [{ op: 'transition', id: estimate, transition: 'Accept', data: { DecidedOn: '2062-03-10' } }], 422, AHEAD);
  await refusedByStore(store, [{ op: 'transition', id: project, transition: 'Award', data: { ContractDate: '2062-03-10', RetentionRate: 0.1, RecoveryRate: 0, VatRate: 0.12 } }], 422, AHEAD);
  await business.do(commands.acceptEstimate, { estimate, startDate: '2026-05-01' });
  await assert.rejects(() => business.do(commands.saveUnitCost, { code: 'X', name: 'X', unit: 'lot', labour: [{ name: 'Helper', unit: 'day', qty: 1, rate: 600 }], date: '2026-13-45' }), /Choose the date/);
});

test('A project that already holds a billing and a payment of 2062 cancels them and goes on', async () => {
  const business = await newBusiness();
  const { store } = business;
  const { project, items: [fill] } = await signedProject(business, { terms: { retentionRate: 0.1, advanceRate: 0 } });
  const does = (command, input) => business.do(command, { project, ...input });
  const percents = [{ item: fill, percent: 50 }];
  business.at('2062-03-12');
  const bill = await does(commands.billProgress, { percents });
  const paid = await does(commands.collect, { amount: 100, method: 'Cheque' });
  business.at('2026-03-12');
  await refusedByStore(store, [rawEntry(project, 4, { Kind: 'Cancel', Cancels: paid.id, Collected: -100, MethodKind: 'Cheque', Pays: bill.id }, '2026-03-12')], 422, /before it was posted/);
  await does(commands.cancelEntry, { entry: paid.id, reason: 'Wrong year' });
  await does(commands.cancelEntry, { entry: bill.id, reason: 'Wrong year' });
  const { position } = await reports.projectSummary(store, { project });
  assert.deepEqual([position.billed, position.collected, position.owed], [0, 0, 0]);
  // Half of 112,000 is 56,000, less 5,600 held
  await does(commands.billProgress, { percents });
  await does(commands.collect, { amount: 50400, method: 'Cheque' });
  assert.equal((await reports.receivables(store, { date: '2026-03-12' })).totals.owed, 0);
  assert.equal((await does(commands.postDay, {})).posted, true);
});

test('A payment that an earlier edition took on a day that does not exist is cancelled on that same day', async () => {
  const business = await newBusiness();
  const { store } = business;
  const { project } = await signedProject(business, { terms: { retentionRate: 0.1, advanceRate: 0.5 } });
  const does = (command, input) => business.do(command, { project, ...input });
  await does(commands.billAdvance);
  const { id } = await does(commands.collect, { amount: 100, method: 'Cheque' });
  await asBefore(store, id, { BusinessDate: '2062-02-31', Period: '2062-02' });
  await does(commands.cancelEntry, { entry: id, reason: 'No such day' });
  assert.equal((await reports.projectSummary(store, { project })).position.collected, 0);
  await does(commands.collect, { amount: 100, method: 'Cheque' });
});

test('A job whose contract was signed with a wrong year still takes its costs', async () => {
  const business = await newBusiness({ date: '2062-03-10' });
  const { project } = await signedProject(business);
  business.at('2026-03-12');
  await business.do(commands.addCost, { project, ...cash(100) });
  await refusedByStore(business.store, [create('projectCost', { Project: project, Kind: 'Other', BusinessDate: '2062-03-10', Period: '2062-03', Description: 'Raw', Qty: 1, Unit: 'lot', Rate: 100, PaidFrom: 'Payable' })], 422, AHEAD);
  assert.equal((await reports.costLedger(business.store, { project })).totals.paid, 100);
});

test('The VAT inside a price is worked out and rounded, and the rest is the cost, as on a delivery', async () => {
  // 805.14 x 12/112 = 86.265, so 86.27 of VAT and 718.87 of cost
  const { shop, does, project } = await withDrawer();
  const { id: supplier } = await shop.run(stock.addSupplier, { name: 'Wholesale', chargesVat: true });
  await shop.run(stock.receiveDelivery, { supplier, location: shop.place, includesVat: true, lines: [{ item: shop.items.nails, qty: 1, unitCost: 805.14 }] });
  const [delivered] = (await shop.rows('receiptLine')).filter((line) => line.UnitCost === 805.14);
  const made = await does(commands.addCost, { kind: 'Material', description: 'Sand', rate: 805.14, vatRate: 0.12, paidFrom: 'Payable', supplier });
  assert.deepEqual([made.inputVat, made.cost], [86.27, 718.87]);
  assert.equal(made.inputVat, delivered.InputVat);
  const { id: extra } = await does(commands.createEstimate, { kind: 'Variation', items: [{ itemNo: 'C', division: 'X', description: 'More', unit: 'lot', qty: 1, material: 718.88 }] });
  await shop.run(commands.sendEstimate, { estimate: extra });
  await shop.run(commands.acceptEstimate, { estimate: extra });
  const [item] = await shop.store.list('estimateItem', { where: { Estimate: extra } });
  assert.equal(item.data.Amount, 805.15);
  // 805.15 x 12/112 = 86.266
  assert.equal((await does(commands.billProgress, { percents: [{ item: item.id, percent: 100 }] })).vat, 86.27);
  assert.ok(project);
});

test('VAT that goes back is only on what takes an earlier entry back', async () => {
  const { shop, project, does } = await withDrawer();
  const [advance] = await shop.store.list('projectEntry');
  await refusedByStore(shop.store, [rawEntry(project, 2, { Kind: 'Collection', Pays: advance.id, Collected: 10, MethodKind: 'Cheque', VatBack: 5 }, DAY)], 422, /only on an entry that cancels/);
  const { id } = await does(commands.addCost, { kind: 'Other', description: 'Rent', rate: 100, paidFrom: 'Payable', supplier: await hardware(shop.store) });
  const { data } = await shop.store.get(id);
  await refusedByStore(shop.store, [create('projectCost', opposite({ ...data, Qty: -1 }, { VatBack: 5 }))], 422, /only on a cost that takes/);
});

/** As an earlier edition kept it: the net was rounded, 718.88, and the VAT was the rest. */
async function asBefore(store, id, amounts) {
  const entry = await store.get(id);
  await store.adopt({ put: [{ ...entry, data: { ...entry.data, ...amounts } }] });
}

test('What an earlier edition rounded the other way is taken back to the centavo', async () => {
  const business = await newBusiness();
  const { store } = business;
  const { id: project } = await business.do(commands.createProject, { name: 'House' });
  const { id: estimate, items: [item] } = await business.do(commands.createEstimate, { project, vatRate: 0.12, items: [{ itemNo: 'A', division: 'X', description: 'Work', unit: 'lot', qty: 1, material: 1437.75 }] });
  await business.do(commands.sendEstimate, { estimate });
  await business.do(commands.acceptEstimate, { estimate, retentionRate: 0 });
  const does = (command, input) => business.do(command, { project, ...input });
  // The contract is 1,610.28 and half of it is 805.14.
  const { id: cost } = await does(commands.addCost, { kind: 'Material', description: 'Sand', rate: 805.14, vatRate: 0.12, paidFrom: 'Payable', supplier: await hardware(store) });
  const bill = await does(commands.billProgress, { percents: [{ item, percent: 50 }] });
  assert.equal(bill.gross, 805.14);
  await asBefore(store, cost, { InputVat: 86.26, Cost: 718.88, VatFirst: undefined });
  await asBefore(store, bill.id, { Vat: 86.26, Income: 718.88, VatFirst: undefined });
  // An upgrade of a server works every computed field out again from what is stored.
  const again = async (id) => { const { type, contentType, data } = await store.get(id); return store.preview(type ?? contentType, data); };
  assert.deepEqual([(await again(cost)).InputVat, (await again(bill.id)).Vat], [86.26, 86.26]);
  await does(commands.reverseCost, { cost, reason: 'Wrong' });
  await does(commands.cancelEntry, { entry: bill.id, reason: 'Wrong' });
  const costs = await store.list('projectCost');
  assert.equal(costs.length, 2);
  assert.deepEqual(costs.map(({ data }) => [data.InputVat, data.Cost, data.Paid]).sort(), [[-86.26, -718.88, -805.14], [86.26, 718.88, 805.14]]);
  const back = (await store.list('projectEntry')).find(({ data }) => data.Cancels === bill.id);
  assert.deepEqual([(await again(costs.find(({ data }) => data.Reverses).id)).InputVat, (await again(back.id)).Vat], [-86.26, -86.26]);
  const { position } = await reports.projectSummary(store, { project });
  assert.deepEqual([position.billed, position.vat], [0, 0]);
  await does(commands.postDay, {});
  const { rows } = await trialBalance(store);
  assert.ok(rows.length > 0);
  assert.ok(rows.every((row) => row.debit === row.credit));
});

test('A site engineer takes back only the own costs, and the office those of everybody', async () => {
  const business = await newBusiness();
  const { store, ctx } = business;
  const { project } = await signedProject(business);
  const owner = ctx.user;
  const people = { owner, engineer: { id: crypto.randomUUID(), name: 'Site', roles: ['Site engineer'] }, keeper: { id: crypto.randomUUID(), name: 'Books', roles: ['Bookkeeper'] } };
  await store.batch([create('staff', { Name: 'Site', Position: 'Site engineer', UserId: people.engineer.id }), create('staff', { Name: 'Books', Position: 'Bookkeeper', UserId: people.keeper.id })]);
  const as = (who) => { store.user = people[who]; ctx.user = people[who]; };
  const does = (command, input) => business.do(command, { project, ...input });
  const onAccount = { kind: 'Other', description: 'Rent', rate: 50000, paidFrom: 'Payable', supplier: await hardware(store) };
  as('keeper');
  const big = await does(commands.addCost, onAccount);
  as('engineer');
  const own = await does(commands.addCost, { ...onAccount, rate: 200 });
  assert.equal((await store.get(own.id)).data.EnteredBy, people.engineer.id);
  await assert.rejects(() => does(commands.reverseCost, { cost: big.id, reason: 'x' }), /somebody else/);
  const { data } = await store.get(big.id);
  await refusedByStore(store, [create('projectCost', opposite(data, { Reverses: big.id, EnteredBy: people.engineer.id }))], 422, /somebody else/);
  await does(commands.reverseCost, { cost: own.id, reason: 'Wrong' });
  const next = await does(commands.addCost, { ...onAccount, rate: 300 });
  // A cost of an earlier edition does not say who wrote it.
  await asBefore(store, next.id, { EnteredBy: undefined });
  await assert.rejects(() => does(commands.reverseCost, { cost: next.id, reason: 'x' }), /somebody else/);
  as('keeper');
  for (const cost of [big.id, next.id]) await does(commands.reverseCost, { cost, reason: 'Wrong' });
  assert.equal((await reports.costLedger(store, { project })).totals.paid, 0);
});
