// Money taken out of a drawer and the close of its shift, sent at the same moment to a running server. tests/access-helper.mjs says how to run this.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as books from '../web/parts/books/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import { run } from '../web/engine/run.mjs';
import { id, isLive, make, manilaToday, openBusiness } from './access-helper.mjs';

const ROUNDS = Number(process.env.ROUNDS ?? 40);
const live = { skip: isLive ? false : 'SUITE_SERVER is not set', timeout: 900000 };
const TYPES = ['cashVoucher', 'bankDeposit', 'supplierPayment'];

let ready;
const start = () => (ready ??= prepare());
async function prepare() {
  const at = await openBusiness();
  const stores = { Cashier: await at.storeOf('Cashier'), Supervisor: await at.storeOf('Supervisor') };
  const supplier = await at.allowed('Owner', make('supplier', { Name: `Sample supplier ${id().slice(0, 8)}` }));
  const ctxOf = (role, shift) => ({ now: new Date(), businessDate: manilaToday(), user: stores[role].user, shift, settings: {}, id });
  return { ...at, allowed: at.allowed.bind(at), stores, supplier, ctxOf };
}

const PAPERS = {
  cashVoucher: () => [books.payVoucher, { payee: 'Corner store', purpose: 'Pails', account: CODES.supplies, amount: 100 }],
  bankDeposit: () => [books.depositToBank, { from: 'Cash', bank: 'Sample Bank', amount: 100 }],
  supplierPayment: ({ supplier }) => [stock.paySupplier, { supplier, method: 'Cash', amount: 100, fromDrawer: true, advance: true }],
};

const wait = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });
const outcome = (sending) => sending.then(() => null, (error) => error.message);

/** Both are made ready first, as on two screens where the button is pressed at the same moment, or the paper `late` by so many milliseconds. */
async function round(at, type, late) {
  const { stores, ctxOf, staff } = at;
  const shift = id();
  await at.allowed('Cashier', make('shift', { Key: shift, Cashier: staff.Cashier, Drawer: `Till ${shift.slice(0, 8)}`, BusinessDate: manilaToday(), OpenedAt: new Date().toISOString(), OpeningCash: 1000 }, shift));
  const [command, input] = PAPERS[type](at);
  const [paper, close] = await Promise.all([command(stores.Supervisor, input, ctxOf('Supervisor', shift)), till.closeShift(stores.Cashier, { shift, counted: { cash: 1000 } }, ctxOf('Cashier', shift))]);
  const [notPaid, notClosed] = await Promise.all([outcome(wait(late).then(() => stores.Supervisor.batch(paper.steps, { key: paper.key }))), outcome(stores.Cashier.batch(close.steps, { key: close.key }))]);
  const [{ state, data }, papers] = await Promise.all([stores.Supervisor.get(shift), stores.Supervisor.list(type, { where: { Shift: shift }, state: 'Posted' })]);
  if (state === 'Open') await run(stores.Cashier, till.closeShift, { shift, counted: { cash: 900 }, note: 'Test' }, ctxOf('Cashier', shift));
  return { notPaid, notClosed, state, expected: data.ExpectedCash, papers: papers.length };
}

for (const type of TYPES) {
  test(`A ${type} and the close of its shift at the same moment: the count never leaves the paper out, ${ROUNDS} times`, live, async (t) => {
    const at = await start();
    const rounds = [];
    for (let count = 0; count < ROUNDS; count++) rounds.push(await round(at, type, (count % 4) * 25));
    assert.equal(rounds.length, ROUNDS);
    const both = rounds.filter(({ notPaid, notClosed }) => !notPaid && !notClosed).length;
    const paid = rounds.filter(({ notPaid }) => !notPaid).length;
    t.diagnostic(`both saved ${both}, only the paper ${paid - both}, only the close ${ROUNDS - paid}`);
    assert.equal(both, 0, `${both} of ${ROUNDS} times both were saved`);
    for (const { notPaid, notClosed, state, expected, papers } of rounds) {
      if (notClosed) {
        assert.deepEqual([state, papers], ['Open', 1]);
        assert.match(notClosed, /should hold 900.*Something was saved while you counted/);
      } else {
        assert.deepEqual([state, papers, expected], ['Closed', 0, 1000]);
        assert.match(notPaid, /This shift is closed.*Open a shift first/);
      }
    }
  });
}
