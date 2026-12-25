// Cash of a project and the close of its shift, sent at the same moment to a running server. tests/access-helper.mjs says how to run this.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as construction from '../web/parts/construction/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { run } from '../web/engine/run.mjs';
import { id, isLive, make, manilaToday, openBusiness } from './access-helper.mjs';
import { driver } from './books-helper.mjs';
import { signedProject } from './construction-helper.mjs';

const ROUNDS = Number(process.env.ROUNDS ?? 40);
const live = { skip: isLive ? false : 'SUITE_SERVER is not set', timeout: 900000 };
const wait = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });
const outcome = (sending) => sending.then(() => null, (error) => error.message);

let ready;
const start = () => (ready ??= prepare());
async function prepare() {
  const at = await openBusiness();
  const stores = { Cashier: await at.storeOf('Cashier'), Supervisor: await at.storeOf('Supervisor') };
  const office = driver(stores.Supervisor, { date: manilaToday(), user: stores.Supervisor.user });
  const { project } = await signedProject(office);
  await office.do(construction.billAdvance, { project });
  const ctxOf = (role, shift) => ({ now: new Date(), businessDate: manilaToday(), user: stores[role].user, shift, settings: {}, id });
  return { ...at, allowed: at.allowed.bind(at), stores, project, ctxOf };
}

// What each does to the 1,000.00 in the drawer.
const PAPERS = {
  projectCost: { command: construction.addCost, input: { kind: 'Other', description: 'Permit', rate: 100, paidFrom: 'Cash' }, holds: 900 },
  projectEntry: { command: construction.collect, input: { amount: 100, method: 'Cash' }, holds: 1100 },
};

async function round(at, type, late) {
  const { stores, ctxOf, staff, project } = at;
  const { command, input, holds } = PAPERS[type];
  const shift = id();
  await at.allowed('Cashier', make('shift', { Key: shift, Cashier: staff.Cashier, Drawer: `Till ${shift.slice(0, 8)}`, BusinessDate: manilaToday(), OpenedAt: new Date().toISOString(), OpeningCash: 1000 }, shift));
  const [paper, close] = await Promise.all([command(stores.Supervisor, { project, ...input }, ctxOf('Supervisor', shift)), till.closeShift(stores.Cashier, { shift, counted: { cash: 1000 } }, ctxOf('Cashier', shift))]);
  const [notSaved, notClosed] = await Promise.all([outcome(wait(late).then(() => stores.Supervisor.batch(paper.steps, { key: paper.key }))), outcome(stores.Cashier.batch(close.steps, { key: close.key }))]);
  const [{ state, data }, papers] = await Promise.all([stores.Supervisor.get(shift), stores.Supervisor.list(type, { where: { Shift: shift } })]);
  if (state === 'Open') await run(stores.Cashier, till.closeShift, { shift, counted: { cash: holds } }, ctxOf('Cashier', shift));
  return { notSaved, notClosed, state, expected: data.ExpectedCash, papers: papers.length };
}

for (const [type, { holds }] of Object.entries(PAPERS)) {
  test(`Cash in a ${type} and the close of its shift at the same moment: the count never leaves it out, ${ROUNDS} times`, live, async (t) => {
    const at = await start();
    const rounds = [];
    for (let count = 0; count < ROUNDS; count++) rounds.push(await round(at, type, (count % 4) * 25));
    assert.equal(rounds.length, ROUNDS);
    const saved = rounds.filter(({ notSaved }) => !notSaved).length;
    const both = rounds.filter(({ notSaved, notClosed }) => !notSaved && !notClosed).length;
    t.diagnostic(`both saved ${both}, only the cash ${saved - both}, only the close ${ROUNDS - saved}`);
    assert.equal(both, 0, `${both} of ${ROUNDS} times both were saved`);
    for (const { notSaved, notClosed, state, expected, papers } of rounds) {
      if (notClosed) {
        assert.deepEqual([state, papers], ['Open', 1]);
        assert.match(notClosed, new RegExp(`should hold ${holds}.*Something was saved while you counted`));
      } else {
        assert.deepEqual([state, papers, expected], ['Closed', 0, 1000]);
        assert.match(notSaved, /This shift is closed.*Open a shift first/);
      }
    }
  });
}
