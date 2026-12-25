// The client never pays more than the contract, and every job can be finished. Contract of the sample: A 112,000.00 and B 112,000.00, together 224,000.00.
import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import { trialBalance } from '../web/parts/books/reports.mjs';
import * as commands from '../web/parts/construction/commands.mjs';
import { waysToPay } from '../web/parts/construction/ways-to-pay.mjs';
import { advanceNotice } from '../web/parts/construction/commands/estimates.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import { newBusiness, refusedByStore } from './books-helper.mjs';
import { approvedVariation, hardware, rawEntry, rawProgress, signedProject } from './construction-helper.mjs';

const terms = (advanceRate, recoveryRate, retentionRate = 0.1) => ({ terms: { advanceRate, recoveryRate, retentionRate } });
const less = (qty) => [{ itemNo: 'C', division: 'Site works', description: 'Less fill', unit: 'cu m', qty: -qty, material: 1000 }];
const more = (qty) => [{ itemNo: 'D', division: 'Site works', description: 'More fill', unit: 'cu m', qty, material: 1000 }];

async function job(given) {
  const business = await newBusiness();
  const made = await signedProject(business, given);
  const { project } = made;
  const does = (command, input = {}) => business.do(command, { project, ...input });
  return {
    ...made, business, does, store: business.store,
    bill: (percents) => does(commands.billProgress, { percents: percents.map(([item, percent]) => ({ item, percent })) }),
    pay: async () => does(commands.collect, { amount: (await reports.projectSummary(business.store, { project })).position.owed, method: 'BankTransfer' }),
    now: () => reports.projectSummary(business.store, { project }),
    finish: () => does(commands.completeProject),
    raw: (data) => reports.contractLedger(business.store, { project }).then(({ rows }) => rawEntry(project, rows.length + 1, data)),
  };
}

/** Every day posted: { account: debit less credit }. */
async function booksOf(business) {
  for (const date of (await reports.daysToPost(business.store)).rows) await business.do(commands.postDay, { date });
  const { rows, balanced } = await trialBalance(business.store);
  assert.ok(balanced && rows.length > 0);
  return Object.fromEntries(rows.map((row) => [row.code, Math.round((row.debit - row.credit) * 100) / 100]));
}

test('The last billing takes back what is left of the advance, so the client pays the contract and no more', async () => {
  // Advance 50% = 112,000. A: 112,000 less retention 11,200 less the agreed 15%, 16,800 = 84,000.
  // B: 112,000 less 11,200 less all that is left, 95,200 = 5,600. Release 22,400. Together 112,000 + 84,000 + 5,600 + 22,400 = 224,000.
  const { items: [a, b], does, bill, pay, now, finish } = await job(terms(0.5, 0.15));
  await does(commands.billAdvance);
  assert.deepEqual(await bill([[a, 100]]).then(({ recovery, netBilled }) => [recovery, netBilled]), [16800, 84000]);
  assert.deepEqual(await bill([[b, 100]]).then(({ recovery, netBilled }) => [recovery, netBilled]), [95200, 5600]);
  await finish();
  await does(commands.releaseRetention);
  await pay();
  assert.deepEqual([(await now()).position.collected, (await now()).position.advanceLeft], [224000, 0]);
  await does(commands.closeProject);
});

test('What the last billing cannot take back of the advance comes off the retention', async () => {
  // Advance 95% = 212,800. All at once: 224,000 less retention 22,400 leaves 201,600, all of it taken back, so 0 to pay and 11,200 of the advance left.
  // Release 22,400 less 11,200 = 11,200. Together 212,800 + 11,200 = 224,000.
  const { items: [a, b], business, does, bill, pay, now, finish, raw, store } = await job(terms(0.95, 0.15));
  await does(commands.billAdvance);
  assert.deepEqual(await bill([[a, 100], [b, 100]]).then(({ recovery, netBilled }) => [recovery, netBilled]), [201600, 0]);
  await finish();
  await refusedByStore(store, [await raw({ Kind: 'Release', Release: 22400 })], 422, /comes off the retention first/);
  assert.deepEqual(await does(commands.releaseRetention).then(({ recovery, netBilled }) => [recovery, netBilled]), [11200, 11200]);
  await pay();
  assert.equal((await now()).position.collected, 224000);
  await does(commands.closeProject);
  const books = await booksOf(business);
  assert.deepEqual([books[CODES.receivable] ?? 0, books[CODES.retentionReceivable] ?? 0, books[CODES.advancesFromClients] ?? 0], [0, 0, 0]);
});

test('A billing that takes back less than the contract needs is refused, by the command and by the store', async () => {
  // Advance 112,000 and a last billing of 224,000 less 22,400 = 201,600 ask 313,600, which is 89,600 above the contract of 224,000.
  const { project, estimate, items: [a, b], business, does, store } = await job(terms(0.5, 0.15));
  await does(commands.billAdvance);
  const all = [[a, 112000, 100], [b, 112000, 100]];
  await refusedByStore(store, [rawProgress(project, 3, estimate, all, 0)], 422, /above the contract of 224000.*Take back at least 89600/);
  await refusedByStore(store, [rawProgress(project, 3, estimate, all, 0, { Recovery: 89599.99 })], 422, /Take back at least 89600/);
  const percents = [a, b].map((item) => ({ item, percent: 100 }));
  await assert.rejects(() => business.do(commands.billProgress, { project, percents, recovery: 89599.99 }), /takes back at least 89600\.00/);
  await store.batch([rawProgress(project, 3, estimate, all, 0, { Recovery: 89600 })]);
});

test('Terms that do not take the advance back evenly say so when they are typed', async () => {
  // 15% of 224,000 = 33,600 taken back by the shares, of an advance of 112,000. At 95% the billings hold only 201,600 after retention: 11,200 is left for it.
  assert.equal(advanceNotice(224000, { RetentionRate: 0.1, AdvanceRate: 0.15, RecoveryRate: 0.15 }), '');
  assert.match(advanceNotice(224000, { RetentionRate: 0.1, AdvanceRate: 0.5, RecoveryRate: 0.15 }), /only 33600\.00 of the advance of 112000\.00.*pay less or nothing\.$/);
  assert.match(advanceNotice(224000, { RetentionRate: 0.1, AdvanceRate: 0.95, RecoveryRate: 0.95 }), /at least 11200\.00 comes off the retention/);
  const business = await newBusiness();
  const { id: project } = await business.do(commands.createProject, { name: 'Sample shed' });
  const { id: estimate } = await business.do(commands.createEstimate, { project, items: more(100) });
  await business.do(commands.sendEstimate, { estimate });
  const { warnings } = await business.do(commands.acceptEstimate, { estimate, retentionRate: 0.1, advanceRate: 0.5, recoveryRate: 0.1 });
  assert.equal(warnings.length, 1);
});

/** Advance 112,000 and A billed at 100%, all paid; then 80 x 1,120 = 89,600 is taken off, so the contract is 134,400. */
async function shrunk() {
  // A: 112,000 less retention 11,200 less recovery 56,000 = 44,800. The client paid 112,000 + 44,800 = 156,800.
  // Advance still open 56,000. Work left 134,400 - 112,000 = 22,400 and the retention of 11,200 can take 33,600 of it. Too much: 22,400.
  const made = await job(terms(0.5));
  await made.does(commands.billAdvance);
  await made.bill([[made.items[0], 100]]);
  await made.pay();
  const { items: [c] } = await approvedVariation(made.business, made.project, less(80));
  assert.equal((await made.now()).overpaid, 22400);
  return { ...made, c, last: () => made.bill([[made.items[1], 100], [c, 100]]) };
}

test('A variation order that takes work off after an advance: the rest is billed, the retention takes its part, what is left is given back, and the job closes', async () => {
  // Last billing 22,400 less retention 2,240 less recovery 20,160 = 0. Release 13,440 less recovery 13,440 = 0. Advance left 56,000 - 20,160 - 13,440 = 22,400.
  // Given back 22,400: the client paid 156,800 - 22,400 = 134,400, the contract.
  const { business, does, last, finish, now } = await shrunk();
  assert.deepEqual(await last().then(({ retention, recovery, netBilled }) => [retention, recovery, netBilled]), [2240, 20160, 0]);
  await finish();
  assert.deepEqual(await does(commands.releaseRetention).then(({ recovery, netBilled }) => [recovery, netBilled]), [13440, 0]);
  await assert.rejects(() => does(commands.closeProject), /22400\.00 of the advance/);
  assert.equal((await does(commands.giveBack, { method: 'BankTransfer', reference: 'TR-1' })).paid, 22400);
  assert.equal((await now()).position.collected, 134400);
  await does(commands.closeProject);
  const books = await booksOf(business);
  // The bank holds what the client paid in the end, and nothing is left open between the two.
  assert.equal(books[CODES.bank], 134400);
  assert.deepEqual([books[CODES.receivable] ?? 0, books[CODES.retentionReceivable] ?? 0, books[CODES.advancesFromClients] ?? 0], [0, 0, 0]);
});

test('Billing everything but the work that was taken off says to mark that too', async () => {
  // A and B at 100% come to 224,000 while the contract is 134,400.
  const { items: [, b], bill } = await shrunk();
  await assert.rejects(() => bill([[b, 100]]), /224000\.00, above the contract of 134400\.00.*Less fill/);
});

test('Money can be given back at once, never more than was paid too much, and a mistake is cancelled', async () => {
  const { does, last, finish, now, raw, store } = await shrunk();
  await assert.rejects(() => does(commands.giveBack, { amount: 22400.01, method: 'Cash' }), /Only 22400\.00/);
  await refusedByStore(store, [await raw({ Kind: 'Return', Advance: -22400.01, Collected: -22400.01, MethodKind: 'Cash' })], 422, /No more than that is given back/);
  await refusedByStore(store, [await raw({ Kind: 'Return', Advance: -22400, Collected: -100, MethodKind: 'Cash' })], 422, /22400.* is paid out/);
  await refusedByStore(store, [await raw({ Kind: 'Return', Advance: -22400, Collected: -22400 })], 422, /Choose how/);
  await refusedByStore(store, [await raw({ Kind: 'Return', Advance: 100 })], 422, /how much is given back/);
  const first = await does(commands.giveBack, { method: 'Cash' });
  assert.equal((await now()).overpaid, 0);
  await does(commands.cancelEntry, { entry: first.id, reason: 'Wrong day' });
  assert.equal((await now()).overpaid, 22400);
  await does(commands.giveBack, { method: 'Cash' });
  // Now 33,600 of the advance is open: the last billing takes 20,160 and the release 13,440.
  await last();
  await finish();
  assert.equal((await does(commands.releaseRetention)).netBilled, 0);
  await does(commands.closeProject);
  assert.equal((await now()).position.collected, 134400);
});

test('What the client still owes comes off first, and only the rest is paid out', async () => {
  // As before, but the billing of 44,800 is not paid: 22,400 comes off it, 22,400 is still owed and no money moves.
  const { items: [a], business, project, does, bill, now } = await job(terms(0.5));
  await does(commands.billAdvance);
  await does(commands.collect, { amount: 112000, method: 'BankTransfer' });
  await bill([[a, 100]]);
  await approvedVariation(business, project, less(80));
  assert.equal((await does(commands.giveBack)).paid, 0);
  const { position, overpaid } = await now();
  assert.deepEqual([position.owed, position.collected, overpaid], [22400, 112000, 0]);
});

test('Extra work after the retention was released is refused with what to do instead', async () => {
  const { items: [a, b], business, project, does, bill, pay, finish, now, raw, store } = await job(terms(0));
  await bill([[a, 100], [b, 100]]);
  const { id: estimate } = await does(commands.createEstimate, { kind: 'Variation', items: more(10) });
  await business.do(commands.sendEstimate, { estimate });
  await finish();
  const release = await does(commands.releaseRetention);
  await does(commands.resumeProject, { reason: 'More work' });
  const advice = /already released.*new project for the extra work/;
  await assert.rejects(() => does(commands.createEstimate, { kind: 'Variation', items: more(10) }), advice);
  await assert.rejects(() => business.do(commands.acceptEstimate, { estimate }), advice);
  await refusedByStore(store, [{ op: 'transition', id: estimate, transition: 'Accept', data: { DecidedOn: '2026-03-10' } }, await raw({ Kind: 'Variation', ContractChange: 11200, Estimate: estimate })], 422, advice);
  // Taking the release back opens the billing again: 10 x 1,120 = 11,200 more.
  await business.do(commands.cancelEntry, { entry: release.id, reason: 'Extra work' });
  await business.do(commands.acceptEstimate, { estimate });
  const [extra] = (await store.list('estimateItem', { where: { Project: project, ItemNo: 'D' } }));
  assert.equal((await bill([[extra.id, 100]])).gross, 11200);
  await finish();
  await does(commands.releaseRetention);
  await pay();
  assert.equal((await now()).position.collected, 235200);
  await does(commands.closeProject);
});

test('A project with approved work that was never billed closes only when the owner says so', async () => {
  // Half of B, 56,000, is never billed.
  const { items: [a, b], project, does, bill, pay, finish, now, store } = await job(terms(0));
  await bill([[a, 100], [b, 50]]);
  await finish();
  await does(commands.releaseRetention);
  await pay();
  await assert.rejects(() => does(commands.closeProject), /56000\.00 of approved work was never billed/);
  await refusedByStore(store, [{ op: 'transition', id: project, transition: 'Close', data: { Key: project } }], 422, /56000.* of approved work was never billed/);
  assert.equal(store.can('transition', 'project', 'Close'), true);
  assert.equal((await does(commands.closeProject, { leaveUnbilled: true })).unbilled, 56000);
  assert.equal((await store.get(project)).data.Unbilled, 56000);
  assert.equal((await now()).state, 'Closed');
  store.user = { ...store.user, roles: ['Supervisor'] };
  assert.equal(store.can('transition', 'project', 'Close'), false);
});

test('The store does not close a project while money is owed, held or to be taken back', async () => {
  const { items: [a, b], business, project, does, bill, pay, finish, store } = await job(terms(0.15));
  const close = (Key = project) => [{ op: 'transition', id: project, transition: 'Close', data: { Key } }];
  await does(commands.billAdvance);
  await finish();
  await refusedByStore(store, close(), 422, /still owes 33600/);
  await pay();
  await refusedByStore(store, close(), 422, /33600.* of the advance is not taken back/);
  await bill([[a, 100], [b, 100]]);
  await pay();
  await refusedByStore(store, close(), 422, /Retention of 22400.* not released/);
  await does(commands.releaseRetention);
  await refusedByStore(store, close(), 422, /still owes 22400/);
  await pay();
  const other = await signedProject(business);
  await refusedByStore(store, close(other.project), 422, /own id/);
  await store.batch(close());
});

test('The owner opens a closed project again, with a reason, and nobody else does', async () => {
  const { items: [a, b], business, project, does, bill, pay, finish, now, store } = await job(terms(0));
  await bill([[a, 100], [b, 100]]);
  await finish();
  await does(commands.releaseRetention);
  await pay();
  await does(commands.closeProject);
  await assert.rejects(async () => does(commands.addCost, { kind: 'Other', description: 'Late bill', rate: 500, paidFrom: 'Payable', supplier: await hardware(store) }), /Closed|closed/);
  await assert.rejects(() => does(commands.reopenProject), /reason/);
  store.user = { ...store.user, roles: ['Supervisor'] };
  await assert.rejects(() => business.do(commands.reopenProject, { project, reason: 'Late bill' }), /Forbidden/);
  store.user = { ...store.user, roles: ['Owner'] };
  await does(commands.reopenProject, { reason: 'Late bill' });
  assert.equal((await now()).state, 'Completed');
  await does(commands.addCost, { kind: 'Other', description: 'Late bill', rate: 500, paidFrom: 'Payable', supplier: await hardware(store) });
  await does(commands.closeProject);
});

test('A project closed with work not billed is opened again, billed in full and closed', async () => {
  const { items: [a, b], does, bill, pay, finish, now } = await job(terms(0, 0, 0));
  await bill([[a, 100], [b, 50]]);
  await pay();
  await finish();
  await does(commands.closeProject, { leaveUnbilled: true });
  await does(commands.reopenProject, { reason: 'The rest was done after all' });
  await bill([[b, 100]]);
  await pay();
  await does(commands.closeProject);
  assert.deepEqual([(await now()).position.collected, (await now()).unbilled], [224000, 0]);
});

test('Cancelling a billing that was paid names the payments to cancel first', async () => {
  // Advance 33,600 paid in two parts, 20,000 and 13,600; then A is billed and paid.
  const { items: [a], business, does, bill, pay, raw, store } = await job(terms(0.15));
  const cancel = (entry) => business.do(commands.cancelEntry, { entry, reason: 'Wrong' });
  const numberOf = async (id) => (await store.get(id)).data.Number;
  const advance = await does(commands.billAdvance);
  const one = await does(commands.collect, { amount: 20000, method: 'Cheque' });
  const two = await does(commands.collect, { amount: 13600, method: 'Cheque' });
  await assert.rejects(() => cancel(advance.id), new RegExp(`already paid this. Cancel the payment first: ${await numberOf(two.id)} of 2026-03-10, ${await numberOf(one.id)} of`));
  await refusedByStore(store, [await raw({ Kind: 'Cancel', Cancels: advance.id, Advance: -33600 })], 422, /already paid this. Cancel the payment first/);
  const billing = await bill([[a, 100]]);
  const three = await pay();
  await assert.rejects(() => cancel(billing.id), new RegExp(`Cancel the payment first: ${await numberOf(three.id)} of 2026-03-10.$`));
  await assert.rejects(() => cancel(advance.id), new RegExp(`already taken back. Cancel first what took it back: ${await numberOf(billing.id)} of`));
  for (const entry of [three.id, billing.id, two.id, one.id, advance.id]) await cancel(entry);
  assert.equal((await reports.projectSummary(store, { project: (await store.get(advance.id)).data.Project })).position.owed, 0);
});

test('A payment is not dated before the billing it pays', async () => {
  // Advance 33,600 on the 10th, A billed on the 20th. A payment on the 15th can pay the advance and nothing of the 20th.
  const { items: [a], business, does, bill, raw, store } = await job(terms(0.15));
  const advance = await does(commands.billAdvance);
  business.at('2026-03-20');
  const billing = await bill([[a, 100]]);
  await assert.rejects(() => does(commands.collect, { amount: 33600.01, method: 'Cheque', date: '2026-03-15' }), /not dated before its billing/);
  const paid = await does(commands.collect, { amount: 33600, method: 'Cheque', date: '2026-03-15' });
  assert.equal((await store.get(paid.id)).data.Pays, advance.id);
  const early = (Pays) => raw({ Kind: 'Collection', Collected: 100, MethodKind: 'Cheque', Pays });
  await refusedByStore(store, [await early(billing.id)], 422, /billing of 2026-03-20/);
  await refusedByStore(store, [await early(undefined)], 422, /names the billing/);
  await does(commands.collect, { amount: 100, method: 'Cheque', date: '2026-03-20' });
});

test('A payment of a project is taken by the ways to pay of the business, and keeps the one that was chosen', async () => {
  const { items: [a, b], project, does, bill, business, store } = await job(terms(0));
  const way = (Name, Kind, more) => ({ op: 'create', contentType: 'payMethod', id: crypto.randomUUID(), data: { Name, Kind, Sort: 1, ...more } });
  const [north, south, account, old] = [way('North bank', 'BankTransfer', { NeedsReference: true }), way('South bank', 'BankTransfer', { Sort: 2 }), way('Charge to account', 'OnCredit'), way('Old wallet', 'EWallet', { Inactive: true })];
  await bill([[a, 50], [b, 50]]);
  // The list is still empty, so the five kinds stand for it.
  assert.deepEqual((await waysToPay(store)).map(({ name }) => name), ['Cash', 'Cheque', 'Bank transfer', 'E-wallet', 'Card']);
  await does(commands.collect, { amount: 100, method: 'Cheque' });
  await store.batch([north, south, account, old]);
  assert.deepEqual((await waysToPay(store)).map(({ name }) => name), ['North bank', 'South bank']);
  await assert.rejects(() => does(commands.collect, { amount: 100, method: north.id }), /reference number of the North bank payment/);
  await assert.rejects(() => does(commands.collect, { amount: 100, method: account.id }), /way it was paid/);
  await assert.rejects(() => does(commands.collect, { amount: 100, method: old.id }), /way it was paid/);
  const { id } = await does(commands.collect, { amount: 100, method: south.id });
  const { data } = await store.get(id);
  assert.deepEqual([data.Method, data.MethodKind], [south.id, 'BankTransfer']);
  const { rows } = await reports.contractLedger(store, { project });
  assert.deepEqual(rows.filter((row) => row.kind === 'Collection').map((row) => row.methodName), ['', 'South bank']);
  // The way to pay may be another kind by the time the payment is cancelled.
  await store.update(south.id, { ...south.data, Kind: 'Cheque' });
  await does(commands.cancelEntry, { entry: id, reason: 'Wrong' });
  const seq = (await store.list('projectEntry', { where: { Project: project } })).length + 1;
  const [billing] = await store.list('projectEntry', { where: { Project: project, Kind: 'Progress' } });
  await refusedByStore(store, [rawEntry(project, seq, { Kind: 'Collection', Pays: billing.id, Collected: 1, MethodKind: 'Cash', Method: north.id }, business.ctx.businessDate)], 422, /not that of the method/);
});
