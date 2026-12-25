// Upgrades a server that already holds vouchers and deposits, and goes on with them. Skipped unless an empty server and the folder of an earlier
// edition are named. Name edition 0.3.22 or an earlier one: its papers do not say yet which journal entry is theirs.
//   git worktree add /tmp/earlier <commit>
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_BEFORE=/tmp/earlier/examples/small-business-suite SUITE_PASSWORD=<of admin> node --test tests/books-upgrade-server.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { randomUUID as id } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const { SUITE_SERVER, SUITE_BEFORE, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER && SUITE_BEFORE ? false : 'SUITE_SERVER or SUITE_BEFORE is not set', timeout: 300000 };
const HERE = new URL('..', import.meta.url).href;
const DAY = new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10);
const password = `${SUITE_PASSWORD}-staff`;
const plan = {
  server: SUITE_SERVER, kind: 'shop', admin: SUITE_USER, password: SUITE_PASSWORD, vat: true, from: '2025-01-01', business: { Name: 'Example Shop' },
  staff: 'Name,Position,SignIn\nOlga Sy,Owner,olga\nKarla Uy,Cashier,karla\n', passwords: () => ({ for: () => password }),
};

/** The program as it is in one folder, with somebody signed in to it. */
async function program(folder) {
  const part = (path) => import(new URL(path, folder).href);
  const [{ ApiStore }, { run }, books, reports, { setUpBusiness }] = await Promise.all(['web/engine/api-store.mjs', 'web/engine/run.mjs', 'web/parts/books/commands.mjs', 'web/parts/books/reports.mjs', 'tools/setup-business.mjs'].map(part));
  const packageDocument = JSON.parse(readFileSync(new URL('package/dist/shop.json', folder), 'utf8'));
  const signIn = async (name) => {
    const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
    await store.login(`${name}@staff.invalid`, password);
    return { store, run: async (command, input, shift) => (await run(store, command, input, { now: new Date(), businessDate: DAY, user: store.user, shift, settings: {}, id })).result };
  };
  return { books, reports, setUpBusiness, signIn, version: packageDocument.package.version };
}

test('Vouchers and deposits from before an upgrade count as they did, and can be voided after it', live, async () => {
  const [before, now] = [await program(pathToFileURL(`${SUITE_BEFORE}/`)), await program(HERE)];
  assert.notEqual(before.version, now.version);
  await before.setUpBusiness(plan, (what, text) => assert.notEqual(what, 'differs', text));
  const [oldOwner, phone] = [await before.signIn('olga'), await before.signIn('karla')];
  const cashier = (await oldOwner.store.list('staff')).find(({ data }) => data.Position === 'Cashier').id;
  const shift = id();
  await phone.store.batch([{ op: 'create', contentType: 'shift', id: shift, data: { Key: shift, Cashier: cashier, Drawer: 'Till 1', BusinessDate: DAY, OpenedAt: new Date().toISOString(), OpeningCash: 5000 } }], { key: id() });

  const water = { payee: 'Corner store', purpose: 'Water', account: '6050', amount: 100 };
  const paid = await phone.run(before.books.payVoucher, water, shift);
  const kept = await phone.run(before.books.payVoucher, { ...water, amount: 40 }, shift);
  const banked = await oldOwner.run(before.books.depositToBank, { amount: 1000 }, shift);
  // Without its entry, as another program could save it there.
  const { steps, result: alone } = await before.books.payVoucher(oldOwner.store, { ...water, amount: 7 }, { now: new Date(), businessDate: DAY, user: oldOwner.store.user, shift, settings: {}, id });
  await oldOwner.store.batch(steps.filter((step) => step.contentType !== 'journal'), { key: id() });
  const waiting = await phone.run(before.books.payVoucher, { ...water, amount: 3 }, shift);
  // Days that do not exist. They were taken then, and a month that is not one could never be closed.
  const wrong = ['2025-02-30', '2025-13-05'].map((BusinessDate) => ({ op: 'create', contentType: 'journal', id: id(), data: {
    BusinessDate, Period: BusinessDate.slice(0, 7), Key: `manual:${id()}`, Origin: 'Manual', Description: 'Wrong date', Lines: [{ Account: '2010', Debit: 9, Credit: 0 }, { Account: '3010', Debit: 0, Credit: 9 }],
  } }));
  for (const step of wrong) await oldOwner.store.batch([step], { key: id() });

  const told = [];
  await now.setUpBusiness({ ...plan, upgrade: true }, (what, text) => { assert.notEqual(what, 'differs', text); told.push(text); });
  assert.ok(told.some((text) => text.includes(`${now.version}, in place of ${before.version}`)), told.join('\n'));
  const owner = await now.signIn('olga');
  const held = async () => {
    const [{ rows }, vouchers, deposits] = await Promise.all([now.reports.trialBalance(owner.store), now.reports.voucherList(owner.store, { all: true }), now.reports.depositList(owner.store, { all: true })]);
    const of = (code) => rows.filter((row) => String(row.code) === code).reduce((sum, row) => sum + row.debit - row.credit, 0);
    return { supplies: of('6050'), cash: of('1010'), bank: of('1050'), vouchers: vouchers.total, deposits: deposits.total };
  };
  assert.deepEqual(await held(), { supplies: 143, cash: -1143, bank: 1000, vouchers: 150, deposits: 1000 });

  // The phone still has the earlier program open. It is told what to do, and saves nothing by half.
  await assert.rejects(() => phone.run(before.books.payVoucher, water, shift), /earlier version of the program, so it was not saved\. Load the page again/);
  await assert.rejects(() => oldOwner.run(before.books.voidVoucher, { voucher: waiting.id, reason: 'Twice' }, shift), /together with its journal entry|Key/);

  await owner.run(now.books.voidVoucher, { voucher: paid.id, reason: 'Twice' }, shift);
  await owner.run(now.books.voidVoucher, { voucher: waiting.id, reason: 'Twice' }, shift);
  await owner.run(now.books.voidVoucher, { voucher: alone.id, reason: 'It has no entry' }, shift);
  await owner.run(now.books.voidDeposit, { deposit: banked.id, reason: 'Not brought' }, shift);
  assert.deepEqual(await held(), { supplies: 40, cash: -40, bank: 0, vouchers: 40, deposits: 0 });
  assert.equal((await owner.store.get(kept.id)).state, 'Posted');
  const clerk = await now.signIn('karla');
  await clerk.run(now.books.payVoucher, { ...water, amount: 60 }, shift);
  assert.deepEqual(await held(), { supplies: 100, cash: -100, bank: 0, vouchers: 100, deposits: 0 });

  const written = (await now.reports.journalList(owner.store)).rows.filter((row) => wrong.some((step) => step.id === row.id));
  assert.deepEqual(written.map((row) => [row.date, row.by]), [['2025-02-30', 'Olga Sy'], ['2025-13-05', 'Olga Sy']]);
  for (const [index, period] of ['2025-02', '2026-01'].entries()) {
    const close = () => owner.run(now.books.closeMonth, { period });
    await assert.rejects(close, new RegExp(`${written[index].number} is dated ${written[index].date}, which is not a day of the calendar. Reverse it`));
    await owner.run(now.books.reverseEntry, { entry: wrong[index].id, reason: 'No such day' });
    await close();
  }
  assert.deepEqual((await now.reports.months(owner.store)).wrongDates, []);
});
