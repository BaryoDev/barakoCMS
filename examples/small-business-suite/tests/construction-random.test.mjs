// Thousands of random entries on a handful of jobs, held against sums kept here in whole centavos.
// STEPS=20000 SEED=7 node --test tests/construction-random.test.mjs runs it longer or another way.
import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import { balanceSheet, trialBalance } from '../web/parts/books/reports.mjs';
import * as commands from '../web/parts/construction/commands.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { entriesOf, percentsOf } from '../web/parts/construction/position.mjs';
import * as reports from '../web/parts/construction/reports.mjs';
import { newBusiness } from './books-helper.mjs';
import { hardware } from './construction-helper.mjs';

const STEPS = Number(process.env.STEPS ?? 1500);
const SEEDS = process.env.SEED ? [Number(process.env.SEED)] : [1, 2];
const cents = (value) => Math.round(Number(value) * 100);

function dice(seed) {
  let state = seed;
  const next = () => { state = (Math.imul(state, 1664525) + 1013904223) >>> 0; return state / 4294967296; };
  return { chance: (share) => next() < share, whole: (from, to) => from + Math.floor(next() * (to - from + 1)), pick: (list) => list[Math.floor(next() * list.length)] };
}

const rates = { retentionRate: [0, 0.05, 0.1, 0.0333], advanceRate: [0, 0.15, 0.3333, 0.5, 0.95], recoveryRate: [undefined, undefined, 0.1, 0.3, 0] };
const priceOf = (luck) => luck.pick([1000, 333.33, 87.65, 1234.56, 12.5]);
const itemsOf = (luck, sign) => Array.from({ length: luck.whole(1, 4) }, (_, at) => ({ itemNo: `${at}`, division: 'Works', description: `Work ${at}`, unit: 'lot', qty: sign * luck.pick([1, 2.5, 33.333, 7]), material: priceOf(luck) }));

/** What a random hand can do to a job. Each answers what it changes in the sums kept here. */
const DOES = {
  async extra({ business, luck }, job) { await sign(business, job, itemsOf(luck, luck.chance(0.65) ? -1 : 1), 'Variation'); },
  async advance({ business, luck }, job) { await business.do(commands.billAdvance, { project: job.id, amount: luck.chance(0.3) ? priceOf(luck) : undefined }); },
  async progress({ business, luck }, job) {
    const before = percentsOf(await entriesOf(business.store, job.id));
    const all = luck.chance(0.25);
    const percents = job.items.map((item) => ({ item, percent: all ? 100 : Math.min(100, (before.get(item) ?? 0) + luck.whole(0, 40)) }));
    const { recovery } = await business.do(commands.billProgress, { project: job.id, percents });
    assert.ok(recovery >= 0);
  },
  async collect({ business, luck }, job) {
    const { position: { owed } } = await reports.projectSummary(business.store, { project: job.id });
    const amount = luck.chance(0.5) ? owed : Math.floor(cents(owed) * luck.whole(1, 99) / 100) / 100;
    await business.do(commands.collect, { project: job.id, amount, method: luck.pick(['Cash', 'Cheque', 'BankTransfer']) });
    job.paid += cents(amount);
  },
  async giveBack({ business }, job) {
    const { paid } = await business.do(commands.giveBack, { project: job.id, method: 'BankTransfer' });
    job.paid -= cents(paid);
  },
  async cancel({ business, luck }, job) {
    const { rows } = await reports.contractLedger(business.store, { project: job.id });
    const entry = luck.pick(rows.slice(-4));
    await business.do(commands.cancelEntry, { entry: entry.id, reason: 'Wrong' });
    job.paid -= cents(entry.collected);
  },
  async cost({ business, luck }, job) { await business.do(commands.addCost, { project: job.id, kind: 'Material', description: 'Sand', rate: priceOf(luck), paidFrom: luck.pick(['Cash', 'Payable', 'Bank']), supplier: await hardware(business.store) }); },
  async complete({ business }, job) { await business.do(commands.completeProject, { project: job.id }); },
  async resume({ business }, job) { await business.do(commands.resumeProject, { project: job.id, reason: 'More work' }); },
  async release({ business }, job) { await business.do(commands.releaseRetention, { project: job.id }); },
  async close({ business }, job) { await business.do(commands.closeProject, { project: job.id, leaveUnbilled: true }); },
  async reopen({ business }, job) { await business.do(commands.reopenProject, { project: job.id, reason: 'Late bill' }); },
};
const OFTEN = Object.entries({ extra: 3, advance: 4, progress: 8, collect: 10, giveBack: 3, cancel: 5, cost: 2, complete: 3, resume: 3, release: 3, close: 2, reopen: 2 }).flatMap(([name, times]) => Array(times).fill(name));

async function sign(business, job, items, kind) {
  const { id: estimate, items: ids } = await business.do(commands.createEstimate, { project: job.id, kind, items });
  await business.do(commands.sendEstimate, { estimate });
  const terms = kind === 'Contract' ? job.terms : {};
  try { await business.do(commands.acceptEstimate, { estimate, ...terms }); } catch (error) { await business.do(commands.declineEstimate, { estimate, reason: 'Too much' }); throw error; }
  job.items.push(...ids);
}

async function newJob({ business, luck }, name) {
  const { id } = await business.do(commands.createProject, { name });
  const job = { id, items: [], paid: 0, terms: Object.fromEntries(Object.entries(rates).map(([field, list]) => [field, luck.pick(list)])) };
  await sign(business, job, itemsOf(luck, 1), 'Contract');
  return job;
}

/** Paid plus owed is never above the contract, but for what a variation order made too much, and that is shown to be given back. */
async function check({ business }, job) {
  const { position, overpaid, state } = await reports.projectSummary(business.store, { project: job.id });
  const [contract, asked] = [cents(position.contract), job.paid + cents(position.owed)];
  assert.equal(cents(position.collected), job.paid);
  const left = state === 'Completed' ? 0 : contract - cents(position.billed);
  const tooMuch = Math.max(0, cents(position.advanceLeft) - cents(position.retentionHeld) - left);
  assert.equal(cents(overpaid), tooMuch);
  assert.ok(asked <= contract + tooMuch, `asked ${asked} of ${contract}, too much ${tooMuch}`);
  assert.ok(cents(position.owed) >= 0 && cents(position.retentionHeld) >= 0 && cents(position.advanceLeft) >= 0);
  if (state === 'Closed') assert.ok(job.paid <= contract && cents(position.owed) === 0);
}

/** What a contractor does at the end, whatever happened before: bill the rest, take the retention, give back, be paid, close. */
async function finish({ business }, job) {
  const now = () => reports.projectSummary(business.store, { project: job.id });
  const go = (command, input = {}) => business.do(command, { project: job.id, ...input });
  let at = await now();
  if (at.state === 'Closed') return;
  if (at.position.released === 0 && at.unbilled > 0) await go(commands.billProgress, { percents: job.items.map((item) => ({ item, percent: 100 })) });
  if ((await now()).state === 'Ongoing') await go(commands.completeProject);
  at = await now();
  if (at.position.retentionHeld > 0) await go(commands.releaseRetention);
  if ((await now()).overpaid > 0) job.paid -= cents((await go(commands.giveBack, { method: 'Cash' })).paid);
  at = await now();
  if (at.position.owed > 0) { await go(commands.collect, { amount: at.position.owed, method: 'Cheque' }); job.paid += cents(at.position.owed); }
  const { unbilled } = await go(commands.closeProject, { leaveUnbilled: true });
  at = await now();
  assert.equal(at.state, 'Closed');
  assert.equal(job.paid + cents(unbilled), cents(at.position.contract));
}

async function booksAddUp({ business }) {
  for (const date of (await reports.daysToPost(business.store)).rows) await business.do(commands.postDay, { date });
  const trial = await trialBalance(business.store);
  assert.ok(trial.balanced && trial.rows.length > 0);
  assert.ok((await balanceSheet(business.store)).balanced);
  const net = Object.fromEntries(trial.rows.map((row) => [row.code, cents(row.debit) - cents(row.credit)]));
  const { rows } = await reports.projectList(business.store);
  assert.ok(rows.length > 0);
  const total = (name) => rows.reduce((sum, row) => sum + cents(row.position[name]), 0);
  assert.deepEqual([CODES.receivable, CODES.retentionReceivable, CODES.advancesFromClients].map((code) => (net[code] ?? 0) + 0), [total('owed'), total('retentionHeld'), 0 - total('advanceLeft')]);
}

for (const seed of SEEDS) {
  test(`${STEPS} random entries: nobody pays above the contract, the books balance and every job can be closed (${seed})`, async (t) => {
    const luck = dice(seed);
    const at = { business: await newBusiness({ date: '2026-01-05' }), luck };
    const [jobs, done, refused] = [[], {}, {}];
    for (let step = 0; step < STEPS; step++) {
      if (step % 150 === 0) jobs.push(await newJob(at, `Job ${step}`));
      if (luck.chance(0.1)) at.business.at(addDays(at.business.ctx.businessDate, 1));
      const [name, job] = [luck.pick(OFTEN), luck.pick(jobs.slice(-3))];
      try {
        await DOES[name](at, job);
        done[name] = (done[name] ?? 0) + 1;
      } catch (error) {
        // A command says no in its own words. What a command lets through, the store takes.
        if (error.name !== 'CommandError') throw error;
        refused[name] = (refused[name] ?? 0) + 1;
      }
      await check(at, job);
      if (step % 500 === 499) await booksAddUp(at);
    }
    for (const job of jobs) await finish(at, job);
    await booksAddUp(at);
    assert.deepEqual(Object.keys(done).sort(), Object.keys(DOES).sort(), 'every kind of entry got through at least once');
    t.diagnostic(`saved ${JSON.stringify(done)}, refused ${JSON.stringify(refused)}`);
  });
}
