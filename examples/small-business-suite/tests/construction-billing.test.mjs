import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import { balanceSheet, trialBalance } from '../web/parts/books/reports.mjs';
import * as commands from '../web/parts/construction/commands.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import { inBooks, newBusiness, refusedByStore } from './books-helper.mjs';
import { approvedVariation, rawEntry, rawProgress, signedProject } from './construction-helper.mjs';

const percents = (items, ...values) => items.map((item, index) => ({ item, percent: values[index] }));

test('A project from advance to retention: every billing worked by hand', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business);
  const bill = (values, list = items) => business.do(commands.billProgress, { project, percents: percents(list, ...values) });

  // Contract 100 x 1,120.00 + 50 x 2,240.00 = 224,000.00. Advance 15 percent = 33,600.00
  assert.equal((await business.do(commands.billAdvance, { project })).netBilled, 33600);
  await business.do(commands.collect, { project, amount: 33600, method: 'Cheque', reference: '000123' });

  // A at 50 percent = 56,000.00; VAT 56,000 - 56,000 / 1.12 = 6,000.00; retention 5,600.00; recovery 15 percent = 8,400.00
  const first = await bill([50, 0]);
  assert.deepEqual([first.gross, first.vat, first.retention, first.recovery, first.netBilled], [56000, 6000, 5600, 8400, 42000]);

  // To date 112,000 + 56,000 = 168,000.00, so this billing is 112,000.00
  const second = await bill([100, 50]);
  assert.deepEqual([second.gross, second.vat, second.retention, second.recovery, second.netBilled], [112000, 12000, 11200, 16800, 84000]);

  // A variation of 10 x 1,120.00 = 11,200.00 brings the contract to 235,200.00
  const extra = await approvedVariation(business, project, [{ division: 'Gate', description: 'Gate', unit: 'set', qty: 10, material: 1000 }]);
  // The last billing: 235,200 - 168,000 = 67,200.00; recovery is what is left, 33,600 - 25,200 = 8,400.00
  const third = await bill([100, 100, 100], [...items, ...extra.items]);
  assert.deepEqual([third.gross, third.retention, third.recovery, third.netBilled], [67200, 6720, 8400, 52080]);

  // Collected 178,080.00 of which 2 percent of 210,000.00 net of VAT was withheld for a certificate
  await business.do(commands.collect, { project, amount: 173880, withheld: 4200, method: 'BankTransfer' });
  await assert.rejects(() => business.do(commands.releaseRetention, { project }), /Mark the project completed/);
  await business.do(commands.completeProject, { project });
  // 10 percent of 235,200.00
  assert.equal((await business.do(commands.releaseRetention, { project })).netBilled, 23520);
  await assert.rejects(() => business.do(commands.closeProject, { project }), /still owes 23520.00/);
  await business.do(commands.collect, { project, amount: 23520, method: 'Cash' });
  const { totals } = await reports.contractLedger(business.store, { project });
  assert.deepEqual(totals, {
    contract: 235200, billed: 235200, vat: 25200, income: 210000, retained: 23520, released: 23520, retentionHeld: 0,
    advance: 33600, recovered: 33600, advanceLeft: 0, collected: 231000, withheld: 4200, owed: 0,
  });
  await business.do(commands.closeProject, { project });

  assert.equal((await business.do(commands.postDay, {})).posted, true);
  const held = Object.fromEntries((await trialBalance(business.store)).rows.map((row) => [row.code, row.debit - row.credit]));
  assert.deepEqual(held, {
    [CODES.cash]: 23520, [CODES.chequesOnHand]: 33600, [CODES.bank]: 173880, [CODES.receivable]: 0, [CODES.retentionReceivable]: 0,
    [CODES.withholdingCredit]: 4200, [CODES.advancesFromClients]: 0, [CODES.outputVat]: -25200, [CODES.projectIncome]: -210000,
  });
  assert.equal((await balanceSheet(business.store)).balanced, true);
});

test('A billing statement shows before, now and to date for each work item', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business);
  await business.do(commands.billProgress, { project, percents: percents(items, 25, 0) });
  const { id } = await business.do(commands.billProgress, { project, percents: percents(items, 75, 10) });
  const statement = await reports.billingStatement(business.store, { entry: id });
  assert.deepEqual(statement.items.map((row) => [row.itemNo, row.percentBefore, row.percent, row.before, row.thisBilling, row.toDate]), [['A', 25, 75, 28000, 56000, 84000], ['B', 0, 10, 0, 11200, 11200]]);
  assert.deepEqual([statement.previous, statement.gross, statement.toDate, statement.percentOfContract], [28000, 67200, 95200, 42.5]);
  assert.equal(statement.note, 'Not an official receipt.');
});

test('The last billing recovers the whole advance even when the shares were rounded', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business, { items: [{ division: 'X', description: 'Works', unit: 'lot', qty: 1, material: 892.85 }], terms: { advanceRate: 0.15 } });
  // 892.85 + 107.14 = 999.99; advance 150.00; a third is 333.33 and its share 50.00
  assert.equal((await business.do(commands.billAdvance, { project })).netBilled, 150);
  const bill = (percent) => business.do(commands.billProgress, { project, percents: percents(items, percent) });
  assert.deepEqual([(await bill(33.3333)).recovery, (await bill(66.6667)).recovery, (await bill(100)).recovery], [50, 50, 50]);
  const { totals } = await reports.contractLedger(business.store, { project });
  assert.deepEqual([totals.billed, totals.advanceLeft], [999.99, 0]);
});

test('A command refuses what the contract does not allow', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business);
  const bill = (values, more = {}) => business.do(commands.billProgress, { project, percents: percents(items, ...values), ...more });
  await assert.rejects(() => bill([101, 0]), /from 0 to 100/);
  await bill([50, 0]);
  await assert.rejects(() => bill([40, 0]), /already billed at 50 percent/);
  await assert.rejects(() => bill([50, 0]), /Nothing new/);
  await assert.rejects(() => bill([60, 0], { recovery: 1 }), /Only 0.00 of the advance/);
  await assert.rejects(() => business.do(commands.collect, { project, amount: 50400.01, method: 'Cash' }), /Only 50400.00 is owed/);
  await assert.rejects(() => business.do(commands.billAdvance, { project, amount: 224000.01 }), /above the contract/);
  await assert.rejects(() => approvedVariation(business, project, [{ division: 'X', description: 'Less wall', unit: 'lot', qty: -200, material: 1000 }]), /below the 56000.00 already billed/);
});

test('The store itself holds the contract, the advance, the retention and the balance', async () => {
  const business = await newBusiness();
  const { store } = business;
  const { project, estimate, items: [a, b] } = await signedProject(business);
  const other = await signedProject(business);
  // 224,000.00 is the contract; a work item of another project or a changed amount cannot raise it
  await refusedByStore(store, [rawProgress(project, 2, estimate, [[a, 112000, 100], [other.items[0], 112000, 100]], 0)], 422, /not of this project/);
  await refusedByStore(store, [rawProgress(project, 2, estimate, [[a, 300000, 100]], 0)], 422, /does not carry its contract amount/);
  await refusedByStore(store, [rawProgress(project, 2, estimate, [[a, 112000, 100], [a, 112000, 100], [b, 112000, 100]], 0)], 422, /twice/);
  await refusedByStore(store, [rawProgress(project, 2, estimate, [[a, 112000, 50]], 0, { GrossToDate: 60000 })], 422, /items add up to 56000/);
  await refusedByStore(store, [rawProgress(project, 2, estimate, [[a, 112000, 50]], 0, { RetentionRate: 0 })], 422, /retention rate/);
  await refusedByStore(store, [rawProgress(project, 3, estimate, [[a, 112000, 50]], 0)], 422, /same moment/);
  await refusedByStore(store, [rawEntry(project, 2, { Kind: 'Advance', Advance: 224000.01 })], 422, /above the contract/);
  await store.batch([rawEntry(project, 2, { Kind: 'Advance', Advance: 10000 })]);
  await refusedByStore(store, [rawProgress(project, 3, estimate, [[a, 112000, 50]], 0, { Recovery: 10000.01 })], 422, /Only 10000(\.0+)? of the advance/);
  await store.batch([rawProgress(project, 3, estimate, [[a, 112000, 100], [b, 112000, 100]], 0, { Recovery: 10000 })]);
  await refusedByStore(store, [rawProgress(project, 4, estimate, [[a, 112000, 100], [b, 112000, 100]], 0)], 422, /224000(\.0+)? is billed so far/);
  // billed 10,000 + 224,000 - 22,400 - 10,000 = 201,600.00
  await refusedByStore(store, [rawEntry(project, 4, { Kind: 'Collection', Collected: 201600.01, MethodKind: 'Cash' })], 422, /Only 201600(\.0+)? is owed/);
  await refusedByStore(store, [rawEntry(project, 4, { Kind: 'Release', Release: 22400 })], 422, /completed before/);
  await business.do(commands.completeProject, { project });
  await refusedByStore(store, [rawEntry(project, 4, { Kind: 'Release', Release: 22400.01 })], 422, /retention held is 22400/);
  await store.batch([rawEntry(project, 4, { Kind: 'Release', Release: 22400 })]);
  await refusedByStore(store, [rawEntry(project, 5, { Kind: 'Release', Release: 22400 })], 422, /already released/);
  await refusedByStore(store, [rawEntry(project, 5, { Kind: 'Variation', ContractChange: 5000, Estimate: other.estimate })], 422, /accepted quotation/);
  await refusedByStore(store, [rawEntry(project, 5, { Kind: 'Collection', Collected: 5, MethodKind: 'Cash', Advance: 5 })], 422, /does not belong/);
});

test('Cancelling posts the exact opposite, last progress billing first, and the work can be billed again', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business);
  await business.do(commands.billAdvance, { project });
  const first = await business.do(commands.billProgress, { project, percents: percents(items, 50, 0) });
  const second = await business.do(commands.billProgress, { project, percents: percents(items, 100, 0) });
  await assert.rejects(() => business.do(commands.cancelEntry, { entry: first.id, reason: 'Wrong percent' }), /later progress billings first/);
  const { id } = await business.do(commands.cancelEntry, { entry: second.id, reason: 'Wrong percent' });
  const [was, now] = [await business.store.get(second.id), await business.store.get(id)];
  for (const field of ['Gross', 'Vat', 'Income', 'Retention', 'NetBilled', 'Receivable', 'Recovery']) assert.equal(now.data[field], -was.data[field], field);
  await assert.rejects(() => business.do(commands.cancelEntry, { entry: second.id, reason: 'Again' }), /already cancelled/);
  const { Number, Gross, Vat, Income, Retention, NetBilled, Receivable, ...copy } = now.data;
  await refusedByStore(business.store, [{ op: 'create', contentType: 'projectEntry', id: crypto.randomUUID(), data: { ...copy, Seq: 6, Cancels: first.id, Recovery: -1 } }], 422, /follow the last billing|exact opposite/);
  assert.equal((await business.do(commands.billProgress, { project, percents: percents(items, 75, 0) })).gross, 28000);
  const { totals } = await reports.contractLedger(business.store, { project });
  assert.deepEqual([totals.billed, totals.recovered], [84000, 12600]);
});

test('Receivables show the age of the oldest billing not fully paid', async () => {
  const business = await newBusiness();
  const { project, items } = await signedProject(business, { terms: { retentionRate: 0.1 } });
  await business.at('2026-03-12').do(commands.billProgress, { project, percents: percents(items, 50, 0) });
  await business.at('2026-04-01').do(commands.billProgress, { project, percents: percents(items, 100, 0) });
  await business.at('2026-04-05').do(commands.collect, { project, amount: 50400, method: 'Cash' });
  const { rows, totals } = await reports.receivables(business.store, { date: '2026-04-11' });
  assert.deepEqual(rows.map((row) => [row.owed, row.retentionHeld, row.since, row.days]), [[50400, 11200, '2026-04-01', 10]]);
  assert.deepEqual(totals, { owed: 50400, retentionHeld: 11200 });
});

test('The store refuses a contract cut below what is billed, a cancellation that is not exact, and amounts below zero', async () => {
  const business = await newBusiness();
  const { store } = business;
  const { project, estimate, items: [a, b] } = await signedProject(business);
  // Billed 156,800.00 of 224,000.00; 60 x 1,120.00 = 67,200.00 less is exactly enough, 61 is too many
  await store.batch([rawProgress(project, 2, estimate, [[a, 112000, 70], [b, 112000, 70]], 0)]);
  const cut = async (qty) => {
    const estimate = await business.do(commands.createEstimate, { project, kind: 'Variation', items: [{ division: 'X', description: 'Less fill', unit: 'cu m', qty: -qty, material: 1000 }] });
    await business.do(commands.sendEstimate, { estimate: estimate.id });
    return [{ op: 'transition', id: estimate.id, transition: 'Accept', data: { DecidedOn: '2026-03-10' } }, rawEntry(project, 3, { Kind: 'Variation', ContractChange: -qty * 1120, Estimate: estimate.id })];
  };
  await refusedByStore(store, await cut(61), 422, /above the contract with its approved variations/);
  await store.batch(await cut(60));

  await refusedByStore(store, [rawEntry(project, 4, { Kind: 'Collection', Collected: -100, MethodKind: 'Cash' })], 422, /below zero/);
  await refusedByStore(store, [rawEntry(project, 4, { Kind: 'Collection', Collected: 100, Withheld: -50, MethodKind: 'Cash' })], 422, /below zero/);
  const { id } = await business.do(commands.collect, { project, amount: 1000, method: 'Cash' });
  const { Pays } = (await store.get(id)).data;
  await refusedByStore(store, [rawEntry(project, 5, { Kind: 'Cancel', Cancels: id, Pays, Collected: -900, MethodKind: 'Cash' })], 422, /exact opposite/);
  await refusedByStore(store, [rawEntry(project, 5, { Kind: 'Cancel', Cancels: id, Pays, Collected: -1000, MethodKind: 'Cheque' })], 422, /exact opposite/);
  await refusedByStore(store, [rawEntry(project, 5, { Kind: 'Cancel', Cancels: id, Collected: -1000, MethodKind: 'Cash' })], 422, /exact opposite/);
  const other = await signedProject(business);
  await refusedByStore(store, [rawEntry(other.project, 2, { Kind: 'Cancel', Cancels: id, Pays, Collected: -1000, MethodKind: 'Cash' })], 422, /exact opposite/);
  await store.batch([rawEntry(project, 5, { Kind: 'Cancel', Cancels: id, Pays, Collected: -1000, MethodKind: 'Cash' })]);
});

test('The store takes entries only for a signed, open project, in the right month', async () => {
  const business = await newBusiness();
  const { store } = business;
  const { project } = await signedProject(business);
  const { id: bidding } = await business.do(commands.createProject, { name: 'Not signed' });
  const advance = { Kind: 'Advance', Advance: 5 };
  await refusedByStore(store, [rawEntry(bidding, 1, advance)], 422, /no signed contract/);
  await refusedByStore(store, [rawEntry(project, 2, { ...advance, Period: '2026-04' })], 422, /2026-04 does not hold the date 2026-03-10/);
  await refusedByStore(store, [rawEntry(project, 2, advance, '10/03/2026')], 422, /dates|date written/);
  await store.batch([rawEntry(project, 2, advance)]);
  await store.batch(inBooks([{ op: 'create', contentType: 'periodClose', id: crypto.randomUUID(), data: { Period: '2026-02', ClosedBy: 'Tester' } }]));
  await refusedByStore(store, [rawEntry(project, 3, advance, '2026-02-20')], 422, /2026-02 is closed/);
});
