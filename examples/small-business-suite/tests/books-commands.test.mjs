import test from 'node:test';
import assert from 'node:assert/strict';
import { ACCOUNTS, CODES, spendingAccounts } from '../web/parts/books/chart.mjs';
import * as books from '../web/parts/books/commands.mjs';
import * as reports from '../web/parts/books/reports.mjs';
import { daysLeft, postWholeDay } from '../web/parts/books/screens/posting.mjs';
import { addCost } from '../web/parts/construction/commands.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { inBooks, journalOf, newBusiness, refusedByStore } from './books-helper.mjs';
import { signedProject } from './construction-helper.mjs';
import { inTurn } from '../web/parts/shared/turns.mjs';

const balances = async (store, options) => Object.fromEntries((await reports.trialBalance(store, options)).rows.map((row) => [row.code, row.debit - row.credit]));

test('Every code the parts post to is on the starter chart, once, with a kind and a side', () => {
  assert.equal(ACCOUNTS.length, 64);
  assert.equal(new Set(ACCOUNTS.map((account) => account.Code)).size, 64);
  const codes = new Set(ACCOUNTS.map((account) => account.Code));
  assert.ok(Object.values(CODES).length > 40);
  assert.deepEqual(Object.entries(CODES).filter(([, code]) => !codes.has(code)), []);
});

test('Opening balances are balanced by the owner capital, and can be posted again only after a reversal', async () => {
  const business = await newBusiness();
  // 50,000 + 200,000 + 80,000 - 30,000 = 300,000 of capital
  const lines = [[CODES.cash, 50000, 0], [CODES.bank, 200000, 0], [CODES.equipment, 80000, 0], [CODES.payable, 0, 30000]].map(([account, debit, credit]) => ({ account, debit, credit }));
  const { id } = await business.do(books.openingBalances, { date: '2026-03-01', lines });
  assert.equal((await balances(business.store))[CODES.ownerEquity], -300000);
  await assert.rejects(() => business.do(books.openingBalances, { lines }), /already posted/);
  await business.do(books.reverseEntry, { entry: id, reason: 'Wrong bank balance' });
  assert.equal((await balances(business.store))[CODES.ownerEquity], 0);
  await business.do(books.openingBalances, { lines });
  assert.equal((await balances(business.store))[CODES.ownerEquity], -300000);
});

test('An entry by hand must balance, name known accounts and carry one side per line', async () => {
  const business = await newBusiness();
  const post = (lines) => business.do(books.postEntry, { description: 'Test', lines });
  await assert.rejects(() => post([{ account: CODES.cash, debit: 100 }, { account: CODES.otherIncome, credit: 99.99 }]), /Debits are 100.00 and credits are 99.99/);
  await assert.rejects(() => post([{ account: CODES.cash, debit: 100 }, { account: '9999', credit: 100 }]), /9999 is not in the chart/);
  await assert.rejects(() => post([{ account: CODES.cash, debit: 100, credit: 100 }, { account: CODES.otherIncome, credit: 100 }]), /either a debit or a credit/);
  await assert.rejects(() => post([{ account: CODES.cash, debit: 1.005 }, { account: CODES.otherIncome, credit: 1.005 }]), /only two decimals/);
  await post([{ account: CODES.cash, debit: '1,250.50' }, { account: CODES.otherIncome, credit: 1250.5 }]);
  assert.equal((await balances(business.store))[CODES.cash], 1250.5);
});

test('The store holds the ledger rules even when no command is used', async () => {
  const { store } = await newBusiness();
  await refusedByStore(store, [journalOf([[CODES.cash, 100, 0], [CODES.otherIncome, 0, 99]])], 422, /must be equal/);
  await refusedByStore(store, [journalOf([[CODES.cash, 100, 0], ['9999', 0, 100]])], 422, /not in the chart/);
  await refusedByStore(store, [journalOf([[CODES.cash, 100, 0], [CODES.otherIncome, 0, 100, { Fund: 'NONE' }]])], 422, /not on the list of funds/);
  const wrongMonth = journalOf([[CODES.cash, 100, 0], [CODES.otherIncome, 0, 100]]);
  wrongMonth.data.Period = '2026-04';
  await refusedByStore(store, [wrongMonth], 422, /2026-04 does not hold the date 2026-03-10/);
  const twice = () => journalOf([[CODES.cash, 100, 0], [CODES.otherIncome, 0, 100]], { key: 'manual:once' });
  await store.batch(inBooks([twice()]));
  await refusedByStore(store, [twice()], 409, /PostedOnce/);
});

test('The last day of every month is a day of that month', async () => {
  const { store } = await newBusiness();
  for (const date of ['2026-01-31', '2026-02-28', '2024-02-29', '2025-04-30', '2025-12-31']) await store.batch(inBooks([journalOf([[CODES.cash, 1, 0], [CODES.otherIncome, 0, 1]], { date })]));
  assert.equal((await store.list('journal')).length, 5);
});

test('A reversal is the exact opposite, happens once, and leaves the entries of other parts alone', async () => {
  const business = await newBusiness();
  const { id } = await business.do(books.postEntry, { description: 'Donated chairs', lines: [{ account: CODES.supplies, debit: 750 }, { account: CODES.cash, credit: 750 }] });
  const reversal = await business.at('2026-03-12').do(books.reverseEntry, { entry: id, reason: 'Posted twice' });
  const stored = await business.store.get(reversal.id);
  assert.deepEqual(stored.data.Lines, [{ Account: CODES.supplies, Debit: 0, Credit: 750 }, { Account: CODES.cash, Debit: 750, Credit: 0 }]);
  assert.equal(stored.data.BusinessDate, '2026-03-12');
  await assert.rejects(() => business.do(books.reverseEntry, { entry: id, reason: 'Again' }), /already reversed/);
  await assert.rejects(() => business.do(books.reverseEntry, { entry: reversal.id, reason: 'Again' }), /itself a reversal/);
  const step = journalOf([[CODES.guestLedger, 100, 0], [CODES.roomIncome, 0, 100]], { origin: 'Hotel', key: 'hotel:2026-03-10:1' });
  await business.store.batch(inBooks([step]));
  await assert.rejects(() => business.do(books.reverseEntry, { entry: step.id, reason: 'No' }), /posted by the hotel part/);
});

test('A cash voucher takes the money out, with input VAT apart, and voiding it puts the money back', async () => {
  const business = await newBusiness();
  // 1,120.00 paid: 1,000.00 of supplies and 120.00 of input VAT
  const { id, journal, amount } = await business.do(books.payVoucher, { payee: 'Tindahan ni Aling Nena', purpose: 'Bond paper', paidFrom: 'Cash', account: CODES.supplies, amount: 1000, inputVat: 120 });
  assert.equal(amount, 1120);
  assert.match((await business.store.get(id)).data.Number, /^CV-2026-00001$/);
  let held = await balances(business.store);
  assert.deepEqual([held[CODES.supplies], held[CODES.inputVat], held[CODES.cash]], [1000, 120, -1120]);
  await assert.rejects(() => business.do(books.reverseEntry, { entry: journal, reason: 'Wrong payee' }), /Void that instead/);
  await business.do(books.voidVoucher, { voucher: id, reason: 'Wrong payee' });
  held = await balances(business.store);
  assert.deepEqual([held[CODES.supplies], held[CODES.inputVat], held[CODES.cash]], [0, 0, 0]);
  await assert.rejects(() => business.do(books.voidVoucher, { voucher: id, reason: 'Again' }), /already void/);
  assert.equal((await reports.voucherList(business.store)).rows.length, 0);
  assert.equal((await reports.voucherList(business.store, { all: true })).rows.length, 1);
});

test('A bank deposit moves the money and books the bank charge', async () => {
  const business = await newBusiness();
  // 10,000.00 of card payments less a charge of 250.00 is 9,750.00 in the bank
  await business.do(books.depositToBank, { from: 'Card', amount: 10000, fee: 250, bank: 'Sample Bank', reference: 'S-1' });
  const held = await balances(business.store);
  assert.deepEqual([held[CODES.bank], held[CODES.bankCharges], held[CODES.cardClearing]], [9750, 250, -10000]);
  await assert.rejects(() => business.do(books.depositToBank, { from: CODES.bank, amount: 5 }), /different account/);
});

test('A closed month refuses entries until it is reopened, and months close in order', async () => {
  const business = await newBusiness({ date: '2026-01-15' });
  const entry = { description: 'Sale', lines: [{ account: CODES.cash, debit: 10 }, { account: CODES.otherIncome, credit: 10 }] };
  await business.do(books.postEntry, entry);
  await assert.rejects(() => business.do(books.closeMonth, { period: '2026-01' }), /not over yet/);
  await business.at('2026-02-10').do(books.postEntry, entry);
  await assert.rejects(() => business.at('2026-03-10').do(books.closeMonth, { period: '2026-02' }), /Close 2026-01 first/);
  await business.do(books.closeMonth, { period: '2026-01' });
  await business.do(books.closeMonth, { period: '2026-02' });
  await assert.rejects(() => business.do(books.postEntry, { ...entry, date: '2026-01-20' }), /2026-01 is closed/);
  await refusedByStore(business.store, [journalOf([[CODES.cash, 1, 0], [CODES.otherIncome, 0, 1]], { date: '2026-01-20' })], 422, /2026-01 is closed/);
  await assert.rejects(() => business.do(books.reopenMonth, { period: '2026-01', note: 'Late bill' }), /Reopen 2026-02 first/);
  await business.do(books.reopenMonth, { period: '2026-02', note: 'Late bill' });
  await business.do(books.reopenMonth, { period: '2026-01', note: 'Late bill' });
  await business.do(books.postEntry, { ...entry, date: '2026-01-20' });
  await business.do(books.closeMonth, { period: '2026-01' });
  assert.deepEqual((await reports.months(business.store)).rows.map((row) => [row.period, row.closed, row.entries]), [['2026-01', true, 2], ['2026-02', false, 1]]);
});

test('The year end leaves every income and expense account at zero and moves the result to retained earnings', async () => {
  const business = await newBusiness({ date: '2025-12-20' });
  const post = (lines) => business.do(books.postEntry, { description: 'Test', lines: lines.map(([account, debit, credit]) => ({ account, debit, credit })) });
  await post([[CODES.cash, 5000, 0], [CODES.salesIncome, 0, 5000]]);
  await post([[CODES.otherDiscount, 200, 0], [CODES.rent, 1500, 0], [CODES.cash, 0, 1700]]);
  await assert.rejects(() => business.do(books.closeYear, { year: 2025 }), /not over yet/);
  // 5,000 - 200 - 1,500 = 3,300
  const { netIncome, ids } = await business.at('2026-01-05').do(books.closeYear, { year: 2025 });
  assert.equal(netIncome, 3300);
  let held = await balances(business.store);
  assert.deepEqual([held[CODES.salesIncome], held[CODES.otherDiscount], held[CODES.rent], held[CODES.retainedEarnings]], [0, 0, 0, -3300]);
  assert.equal((await reports.incomeStatement(business.store, { from: '2025-01-01', to: '2025-12-31' })).netIncome, 3300, 'the closing entry does not empty last year\'s statement');
  await assert.rejects(() => business.do(books.closeYear, { year: 2025 }), /already closed/);

  await business.do(books.postEntry, { date: '2025-12-31', description: 'Late bill', lines: [{ account: CODES.utilities, debit: 300 }, { account: CODES.payable, credit: 300 }] });
  assert.equal((await business.do(books.closeYear, { year: 2025 })).netIncome, -300);
  held = await balances(business.store);
  assert.deepEqual([held[CODES.utilities], held[CODES.retainedEarnings]], [0, -3000]);

  await business.do(books.reverseEntry, { entry: ids[0], reason: 'Wrong year end' });
  held = await balances(business.store, { to: '2025-12-31' });
  assert.equal(held[CODES.salesIncome], -5000, 'the reversal is dated in the year it undoes');
});

test('1,000 random entries keep the trial balance equal and the balance sheet balanced', async () => {
  const business = await newBusiness({ date: '2026-10-01' });
  const [{ id: TaxSetting }] = await business.store.list('taxSetting');
  let seed = 20260310;
  const next = (below) => { seed = (seed * 48271) % 2147483647; return seed % below; };
  const code = () => ACCOUNTS[next(ACCOUNTS.length)].Code;
  let expected = 0;
  for (let batch = 0; batch < 20; batch++) {
    const steps = Array.from({ length: 50 }, () => {
      const cents = Array.from({ length: 1 + next(4) }, () => 1 + next(9_999_999));
      const sum = cents.reduce((a, b) => a + b, 0);
      expected += sum;
      const date = `2026-0${1 + next(9)}-${String(1 + next(28)).padStart(2, '0')}`;
      const step = journalOf([...cents.map((value) => [code(), value / 100, 0]), [code(), 0, sum / 100]], { date });
      return { ...step, data: { ...step.data, TaxSetting } };
    });
    await business.store.batch(inBooks(steps));
  }
  const trial = await reports.trialBalance(business.store);
  assert.equal((await business.store.list('journal')).length, 1000);
  assert.equal(trial.balanced, true);
  assert.equal(trial.totals.debits, expected / 100);
  assert.equal(trial.totals.credits, expected / 100);
  for (const to of ['2026-02-15', '2026-05-31', '2026-09-28']) assert.equal((await reports.balanceSheet(business.store, { to })).balanced, true);
  await business.at('2027-01-10').do(books.closeYear, { year: 2026 });
  const closed = await reports.trialBalance(business.store);
  const results = closed.rows.filter((row) => ['Income', 'Expense'].includes(row.kind));
  assert.ok(results.length > 30);
  assert.ok(results.every((row) => row.debit === 0 && row.credit === 0));
  assert.equal(closed.balanced, true);
});

const openShift = async (business, date, OpeningCash = 1000) => {
  const [staff] = await business.store.list('staff');
  const shift = crypto.randomUUID();
  const At = `${date}T04:00:00Z`;
  await business.store.batch([{ op: 'create', contentType: 'shift', id: shift, data: { Key: shift, Cashier: staff.id, Drawer: 'Till 1', BusinessDate: date, OpenedAt: At, OpeningCash } }]);
  return { shift, close: (cash) => business.store.batch(inTurn({ id: () => crypto.randomUUID() }, { shifts: [shift] }, [{ op: 'transition', id: shift, transition: 'Close', data: { Key: shift, ClosedAt: At, CountedCash: cash, ExpectedCash: cash, OverShort: 0, Report: {} } }])) };
};

test('A voucher and a deposit are voided only while their shift is open', async () => {
  const business = await newBusiness();
  const { shift, close } = await openShift(business, '2026-03-10', 5000);
  business.ctx.shift = shift;
  const voucher = await business.do(books.payVoucher, { payee: 'Corner store', purpose: 'Water', account: CODES.supplies, amount: 100 });
  const deposit = await business.do(books.depositToBank, { from: 'Cash', amount: 900 });
  assert.equal(await books.isFinal(business.store, shift), false);
  await close(4000);
  business.ctx.shift = null;
  assert.equal(await books.isFinal(business.store, shift), true);
  await assert.rejects(() => business.do(books.voidVoucher, { voucher: voucher.id, reason: 'Wrong payee' }), /report is final.*dated today/);
  await assert.rejects(() => business.do(books.voidDeposit, { deposit: deposit.id, reason: 'Wrong bank' }), /report is final.*dated today/);
});

test('A month with an open shift stays open, and says which shift it is', async () => {
  const business = await newBusiness({ date: '2026-01-31' });
  const { close } = await openShift(business, '2026-01-31');
  const later = business.at('2026-02-03');
  await assert.rejects(() => later.do(books.closeMonth, { period: '2026-01' }), /2026-01-31 at Till 1 is still open/);
  await close(1000);
  await later.do(books.closeMonth, { period: '2026-01' });
});

test('A clerk pays out a large amount only with the approval of a supervisor, which the supervisor gives', async () => {
  const business = await newBusiness();
  const boss = business.store.user;
  const [staff] = await business.store.list('staff');
  const clerk = { id: crypto.randomUUID(), name: 'Clerk', roles: ['Cashier'] };
  await business.store.batch([{ op: 'create', contentType: 'staff', id: crypto.randomUUID(), data: { Name: clerk.name, Position: 'Cashier', UserId: clerk.id } }]);
  business.store.user = clerk;
  business.ctx.user = clerk;
  const voucher = { payee: 'Plumber', purpose: 'Repairs', account: CODES.supplies, amount: 1000.01 };
  const room = async () => { const { limit, paid, left } = await books.voucherRoom(business.store, business.ctx); return [limit, paid, left].map((value) => value.toNumber()); };
  assert.deepEqual(await room(), [1000, 0, 1000]);
  await business.do(books.payVoucher, { ...voucher, amount: 700 });
  assert.deepEqual(await room(), [1000, 700, 300]);
  await assert.rejects(() => business.do(books.payVoucher, { ...voucher, amount: 300.01 }), /in a day needs the approval/);
  await business.do(books.payVoucher, { ...voucher, amount: 300 });
  await assert.rejects(() => business.do(books.payVoucher, voucher), /needs the approval/);
  const as = { give: async (steps) => { business.store.user = boss; await business.store.batch(steps); business.store.user = clerk; } };
  const { id } = await business.do(withApproval(books.payVoucher, as), { ...voucher, approvedBy: staff.id, approvalReason: 'Water on the floor' });
  const { data } = await business.store.get(id);
  assert.equal(data.ApprovedBy, staff.id);
  const approval = (await business.store.get(data.Approval)).data;
  assert.deepEqual([approval.Amount, approval.Reason, approval.Subject], [1000.01, 'Water on the floor', 'Plumber']);
  business.store.user = boss;
  assert.equal(await books.voucherRoom(business.store, { ...business.ctx, user: boss }), null);
});

test('Days of a closed month that are not in the books are listed, marked as closed', async () => {
  const business = await newBusiness({ date: '2026-01-05' });
  await business.store.batch(inBooks([journalOf([[CODES.cash, 5, 0], [CODES.otherIncome, 0, 5]], { date: '2026-01-05' })]));
  const { project } = await signedProject(business);
  business.at('2026-02-03');
  await business.do(addCost, { project, kind: 'Material', description: 'Cement', qty: 1, rate: 500, paidFrom: 'Cash', date: '2026-01-20' });
  await business.do(books.closeMonth, { period: '2026-01' });
  await business.do(addCost, { project, kind: 'Material', description: 'Sand', qty: 1, rate: 200, paidFrom: 'Cash' });
  const { store } = business;
  let asked = 0;
  const counting = { definition: (type) => store.definition(type), can: (...what) => store.can(...what), get: (id) => store.get(id), list: (...what) => { asked += 1; return store.list(...what); } };
  const rows = await daysLeft(counting, { from: '2026-01-01', to: '2026-02-28' }, { ...business.ctx, tenant: null });
  assert.ok(asked < 20, `59 days are read together, not one by one: ${asked} questions`);
  assert.deepEqual(rows, [{ date: '2026-01-20', closed: true, parts: ['Projects'], total: 500 }, { date: '2026-02-03', closed: false, parts: ['Projects'], total: 200 }]);
  assert.deepEqual((await business.do(postWholeDay, { date: '2026-02-03' })).parts, ['Projects']);
  assert.equal((await daysLeft(store, { from: '2026-02-01', to: '2026-02-28' }, { ...business.ctx, tenant: null })).length, 0);
});

test('A voucher offers the costs of projects only in a business that has projects', async () => {
  const { store } = await newBusiness();
  const accounts = (await store.list('account')).map(({ data }) => data);
  const groups = (projects) => new Set(spendingAccounts(accounts, { projects }).map((account) => account.Group));
  assert.ok(groups(true).has('Project costs'));
  assert.ok(groups(false).size > 3);
  assert.equal(groups(false).has('Project costs'), false);
  assert.equal(spendingAccounts(accounts, { projects: true }).length - spendingAccounts(accounts, { projects: false }).length, 6);
});
