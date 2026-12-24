// What a clerk or a cashier can write into the books when they skip the screens. tests/access-helper.mjs says how to run this on a server.
import test from 'node:test';
import assert from 'node:assert/strict';
import { CODES } from '../web/parts/books/chart.mjs';
import { dated, id, isLive, make, manilaToday, move, oldDay, openBusiness } from './access-helper.mjs';
import { taxSettings } from './books-helper.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { inTurn } from '../web/parts/shared/turns.mjs';

const where = isLive ? 'on the server' : 'in the local store';
let opened;
const business = () => (opened ??= openBusiness());
const CLERKS = ['Front desk', 'Cashier'];
const LIMIT = 1000;

const line = (Account, Debit, Credit = 0) => ({ Account, Debit, Credit });
const entry = (Origin, Key, date, Lines, more = {}) => make('journal', { ...dated(date), Key, Origin, Description: 'Test', Lines, ...more });
const manual = (Lines, date = manilaToday()) => entry('Manual', `manual:${id()}`, date, Lines);
const taken = [line(CODES.supplies, 5000), line(CODES.cash, 0, 5000)];

function voucher(amount, more = {}) {
  const paper = id();
  const { shown = [line(CODES.supplies, amount), line(CODES.cash, 0, amount)], ...data } = more;
  return [
    make('cashVoucher', { ...dated(manilaToday()), Payee: 'Corner store', Purpose: 'Pails', PaidFrom: CODES.cash, Lines: [{ Account: CODES.supplies, Amount: amount }], Amount: amount, ...data }, paper),
    entry('Cash', `voucher:${paper}`, manilaToday(), shown, { SourceId: paper }),
  ];
}

const openShift = (staff, date = manilaToday(), Key = id()) => make('shift', { Key, Cashier: staff, Drawer: `Till ${id().slice(0, 8)}`, BusinessDate: date, OpenedAt: new Date().toISOString(), OpeningCash: 1000 }, Key);
const closeShift = (shift, cash) => inTurn({ id }, { shifts: [shift] }, [move(shift, 'Close', { Key: shift, ClosedAt: new Date().toISOString(), CountedCash: cash, ExpectedCash: cash, OverShort: 0, Report: {} })]);

test(`An entry by hand is for the owner, the supervisor and the bookkeeper, ${where}`, async () => {
  const { allowed, refused } = bound(await business());
  for (const role of CLERKS) {
    await refused(role, manual(taken));
    await refused(role, entry('Opening', `opening:${id()}`, manilaToday(), taken));
    await refused(role, entry('Closing', `yearend:${id()}`, manilaToday(), taken));
    await refused(role, entry('Purchase', `purchase:${id()}`, manilaToday(), taken));
  }
  await allowed('Bookkeeper', manual(taken));
});

/** Two days long ago: not registered for VAT on the first, registered on the second. Neither touches the setting of today. */
async function twoDays({ allowed }) {
  const day = oldDay();
  const steps = taxSettings([{ from: day, registered: false }, { from: addDays(day, 1) }, { from: addDays(day, 2) }]).slice(0, 2);
  await allowed('Owner', ...steps);
  return { days: [day, addDays(day, 1)], settings: steps.map((step) => step.id) };
}

/** 1,120.00 paid, 120.00 of it written as VAT to claim. */
function claiming(date, more = {}) {
  const paper = id();
  const lines = [line(CODES.supplies, 1000), line(CODES.inputVat, 120), line(CODES.cash, 0, 1120)];
  return [
    make('cashVoucher', { ...dated(date), Payee: 'Corner store', Purpose: 'Pails', PaidFrom: CODES.cash, Lines: [{ Account: CODES.supplies, Amount: 1000 }, { Account: CODES.inputVat, Amount: 120 }], Amount: 1120, ...more }, paper),
    entry('Cash', `voucher:${paper}`, date, lines, { SourceId: paper, ...more }),
  ];
}

test(`VAT is claimed only on a day the business is registered for it, whoever asks, ${where}`, async () => {
  const { allowed, refused } = bound(await business());
  const { days: [before, after], settings: [none, registered] } = await twoDays({ allowed });
  for (const role of ['Bookkeeper', 'Supervisor', 'Owner']) {
    for (const TaxSetting of [undefined, none, registered]) await refused(role, claiming(before, { TaxSetting }), /not registered for VAT/);
    for (const TaxSetting of [undefined, none]) await refused(role, claiming(after, { TaxSetting }), /not registered for VAT/);
    await refused(role, manual([line(CODES.inputVat, 120), line(CODES.cash, 0, 120)], before), /not registered for VAT/);
  }
  const [small, booked] = claiming(manilaToday(), { TaxSetting: none });
  Object.assign(small.data, { Lines: [{ Account: CODES.supplies, Amount: 100 }, { Account: CODES.inputVat, Amount: 12 }], Amount: 112 });
  booked.data.Lines = [line(CODES.supplies, 100), line(CODES.inputVat, 12), line(CODES.cash, 0, 112)];
  for (const role of CLERKS) await refused(role, [small, booked], /not registered for VAT/);

  await allowed('Bookkeeper', ...claiming(after, { TaxSetting: registered }));
  await allowed('Bookkeeper', manual([line(CODES.supplies, 1120), line(CODES.cash, 0, 1120)], before));
});

test(`A clerk posts a day only to the accounts a day uses and under the next key of that day, ${where}`, async () => {
  const { allowed, refused } = bound(await business());
  const date = oldDay();
  const room = [line(CODES.guestLedger, 1000), line(CODES.roomIncome, 0, 1000)];
  await refused('Front desk', entry('Hotel', `hotel:${date}:1`, date, taken), /not one that/);
  await refused('Front desk', entry('Hotel', `hotel:${date}:2`, date, room), /next/);
  await refused('Front desk', entry('Hotel', `HOTEL:${date}:1`, date, room), /key/);
  await allowed('Front desk', entry('Hotel', `hotel:${date}:1`, date, room));
  await refused('Front desk', entry('Hotel', `hotel:${date}:1`, date, room));
  await allowed('Front desk', entry('Hotel', `hotel:${date}:2`, date, room));

  const sale = [line(CODES.cash, 1120), line(CODES.salesIncome, 0, 1000), line(CODES.outputVat, 0, 120)];
  await refused('Cashier', entry('Till', `Till:${date}:1`, date, taken, { SourceId: `Till:${date}` }), /not one that/);
  await refused('Cashier', entry('Till', `Till:${date}:1`, date, sale, { SourceId: `till:${date}` }), /key/);
  await refused('Cashier', entry('Till', `Till:${date}:1`, date, sale), /key/);
  await allowed('Cashier', entry('Till', `Till:${date}:1`, date, sale, { SourceId: `Till:${date}` }));
});

test(`Nobody takes the key of a day, a voucher or a reversal beforehand, ${where}`, async () => {
  const { allowed, refused } = bound(await business());
  const date = oldDay();
  const plain = [line(CODES.supplies, 1), line(CODES.cash, 0, 1)];
  const first = manual(plain);
  await allowed('Bookkeeper', first);
  for (const key of [`hotel:${date}:1`, `Till:${date}:1`, `Stock:${date}:1`, `construction:${date}:1`, `voucher:${id()}`, `deposit:${id()}`, `reverse:${first.id}`, 'opening:1', 'yearend:2026:1']) {
    await refused('Owner', entry('Manual', key, date, plain), /key/);
  }
  await refused('Owner', entry('Manual', `reverse:${first.id}`, date, [line(CODES.cash, 2), line(CODES.supplies, 0, 2)], { Reverses: first.id }), /revers/);
  await allowed('Owner', entry('Manual', `reverse:${first.id}`, manilaToday(), [line(CODES.cash, 1), line(CODES.supplies, 0, 1)], { Reverses: first.id }));
});

test(`A line of an entry is one amount in centavos on one side, ${where}`, async () => {
  const { refused } = bound(await business());
  const bad = {
    'below zero': [line(CODES.cash, -5), line(CODES.supplies, 5), line(CODES.bank, 0, 0)],
    'below zero on both sides': [line(CODES.cash, -5), line(CODES.supplies, 0, -5)],
    'parts of a centavo': [line(CODES.supplies, 100.004), line(CODES.cash, 0, 100)],
    'both sides': [line(CODES.supplies, 5, 5), line(CODES.cash, 5, 5)],
  };
  for (const [what, lines] of Object.entries(bad)) {
    const { status, text } = await (await business()).send('Bookkeeper', [manual(lines)]);
    assert.ok([400, 422].includes(status), `${what} was answered with ${status} ${text}`);
  }
  await refused('Bookkeeper', manual([line(CODES.supplies, 100.004), line(CODES.cash, 0, 100)]), /centavo/);
});

test(`The entry of a voucher says what the voucher says, ${where}`, async () => {
  const { allowed, refused } = bound(await business());
  await refused('Cashier', voucher(100, { shown: [line(CODES.supplies, 9000), line(CODES.cash, 0, 9000)] }), /voucher/);
  await refused('Cashier', voucher(100, { shown: [line(CODES.ownerDrawings, 100), line(CODES.cash, 0, 100)] }), /voucher/);
  await refused('Cashier', voucher(100, { shown: [line(CODES.cash, 100), line(CODES.supplies, 0, 100)] }), /voucher/);
  await refused('Cashier', entry('Cash', `voucher:${id()}`, manilaToday(), taken, { SourceId: id() }), /voucher/);
  const paper = voucher(100);
  await allowed('Cashier', ...paper);
  await refused('Cashier', entry('Cash', `reverse:${paper[1].id}`, manilaToday(), [line(CODES.cash, 100), line(CODES.supplies, 0, 100)], { Reverses: paper[1].id, SourceId: paper[0].id }), /void/);
});

const CLERK_DAY = (person) => `${person}|${manilaToday()}`;

/** What a clerk may still pay out today without an approval, whatever earlier checks on the same server paid. */
async function leaveRoom(at, role, amount) {
  const store = await at.storeOf('Owner');
  const { UserId } = (await store.get(at.staff[role])).data;
  const held = await store.list('cashVoucher', { where: { ClerkDay: CLERK_DAY(UserId) }, state: 'Posted' });
  await setLimit(at, held.reduce((sum, { data }) => sum + data.Amount, 0) + amount);
}

async function setLimit(at, VoucherLimit) {
  const store = await at.storeOf('Owner');
  const [held] = await store.list('business');
  if (held) await store.update(held.id, { ...held.data, VoucherLimit }, { version: held.version });
  else await at.allowed('Owner', make('business', { Name: 'Test Suite', Address: 'Sample Town', Kind: 'Shop', VoucherLimit }));
}

test(`A clerk pays out a large amount only with an approval that fits and was not used, ${where}`, async () => {
  const at = await business();
  const { allowed, refused } = bound(at);
  await leaveRoom(at, 'Cashier', LIMIT);
  await refused('Cashier', voucher(LIMIT + 1), /approv/);
  await allowed('Cashier', ...voucher(LIMIT));
  await refused('Front desk', voucher(5000, { ApprovedBy: at.staff.Owner }), /approv/);
  await refused('Cashier', voucher(100, { ApprovedBy: at.staff.Owner }), /approv/);
  await allowed('Bookkeeper', ...voucher(5000));
  await refused('Cashier', approval(at, 'Owner'));
  await refused('Cashier', approval(at, 'Cashier'));

  const given = approval(at, 'Supervisor');
  await allowed('Supervisor', given);
  await refused('Cashier', voucher(5001, { Approval: given.id }), /approv/);
  await refused('Cashier', voucher(5000, { Approval: given.id, Payee: 'Somebody else' }), /approv/);
  await allowed('Cashier', ...voucher(5000, { Approval: given.id }));
  await refused('Cashier', voucher(5000, { Approval: given.id }));
  for (const other of [{ Action: 'Refund' }, { BusinessDate: '2026-01-01' }]) {
    const wrong = approval(at, 'Supervisor', other);
    await allowed('Supervisor', wrong);
    await refused('Cashier', voucher(5000, { Approval: wrong.id }), /approv/);
  }
});

test(`Several small vouchers of one clerk count together, also in one save and at the same moment, ${where}`, async () => {
  const at = await business();
  const { allowed, refused } = bound(at);
  await leaveRoom(at, 'Cashier', LIMIT);
  await refused('Cashier', [...voucher(600), ...voucher(600)], /approv/);
  await allowed('Cashier', ...voucher(600));
  await refused('Cashier', voucher(600), /approv/);
  await refused('Cashier', voucher(600, { ClerkDay: 'somebody else', ClerkTurn: 1 }), /approv/);
  await refused('Cashier', voucher(600, { ...dated('2026-01-05') }), /dated today/);
  const spared = approval(at, 'Supervisor');
  await allowed('Supervisor', spared);
  await allowed('Cashier', ...voucher(5000, { Approval: spared.id }));
  await allowed('Cashier', ...voucher(400));
  await refused('Cashier', voucher(0.01), /approv/);

  await leaveRoom(at, 'Cashier', LIMIT);
  const answers = await Promise.all(Array.from({ length: 8 }, () => at.send('Cashier', voucher(600))));
  assert.equal(answers.length, 8);
  assert.equal(answers.filter(({ status }) => status === 200).length, 1, JSON.stringify(answers));
  assert.ok(answers.every(({ status }) => [200, 409, 422].includes(status)), JSON.stringify(answers));
});

test(`The owner sets how much, 0 asks always, and nobody else changes it, ${where}`, async () => {
  const at = await business();
  const { allowed, refused } = bound(at);
  await setLimit(at, 0);
  await refused('Front desk', voucher(1), /approv/);
  await setLimit(at, undefined);
  await refused('Front desk', voucher(LIMIT + 1), /approv/);
  const cashier = await at.storeOf('Cashier');
  const [held] = await cashier.list('business');
  await assert.rejects(() => cashier.update(held.id, { ...held.data, VoucherLimit: 9999 }, { version: held.version }), (error) => error.status === 403);
  await leaveRoom(at, 'Cashier', 100000);
  await allowed('Cashier', ...voucher(5000));
});

test(`The report of a closed shift is final for vouchers and deposits too, ${where}`, async () => {
  const at = await business();
  const { allowed, refused } = bound(at);
  const shift = await allowed('Cashier', openShift(at.staff.Cashier));
  const [early, late] = [voucher(300, { Shift: shift }), voucher(500, { Shift: shift })];
  await allowed('Cashier', ...early);
  await allowed('Cashier', ...late);
  const back = (paper, amount) => entry('Cash', `reverse:${paper[1].id}`, manilaToday(), [line(CODES.cash, amount), line(CODES.supplies, 0, amount)], { Reverses: paper[1].id, SourceId: paper[0].id });
  await allowed('Owner', move(early[0].id, 'Void', { VoidReason: 'Written twice' }), back(early, 300));
  const deposit = make('bankDeposit', { ...dated(manilaToday()), FromAccount: CODES.cash, BankAccount: CODES.bank, Amount: 100, Shift: shift });
  await allowed('Supervisor', deposit);
  await allowed('Cashier', ...closeShift(shift, 400));

  await refused('Owner', move(late[0].id, 'Void', { VoidReason: 'Too late' }), /closed/);
  await refused('Owner', move(deposit.id, 'Void', { VoidReason: 'Too late' }), /closed/);
  await refused('Cashier', voucher(200, { Shift: shift }), /closed/);
  await refused('Supervisor', make('bankDeposit', { ...deposit.data }), /closed/);
});

test(`Money comes out of the own drawer, and the owner or a supervisor may name another, ${where}`, async () => {
  const at = await business();
  const { allowed, refused } = bound(at);
  const shift = await allowed('Cashier', openShift(at.staff.Cashier));
  const deposit = () => make('bankDeposit', { ...dated(manilaToday()), FromAccount: CODES.cash, BankAccount: CODES.bank, Amount: 100, Shift: shift });
  await refused('Front desk', voucher(100, { Shift: shift }), /own drawer/);
  await refused('Front desk', deposit(), /own drawer/);
  await allowed('Front desk', ...voucher(100));
  await allowed('Cashier', ...voucher(100, { Shift: shift }));
  await allowed('Supervisor', deposit());
  await allowed('Supervisor', ...voucher(100, { Shift: shift }));
  // 1,000.00 at the start, less two vouchers and one deposit of 100.00.
  await allowed('Cashier', ...closeShift(shift, 700));
});

test(`A month closes only once its last shift is closed, ${where}`, async () => {
  const at = await business();
  const { allowed, refused } = bound(at);
  const month = manilaToday().slice(0, 7);
  const shift = await allowed('Cashier', openShift(at.staff.Cashier));
  await refused('Bookkeeper', closeOf(month), /open shift/);
  await allowed('Cashier', ...closeShift(shift, 1000));
  const close = await allowed('Bookkeeper', closeOf(month));
  await refused('Bookkeeper', manual(taken), /is closed/);
  await allowed('Owner', move(close, 'Reopen', { Note: 'This check is done' }));
});

const closeOf = (Period) => make('periodClose', { Period, ClosedBy: 'Test' });

function approval({ staff }, by, more = {}) {
  return make('approval', { Action: 'Voucher', Subject: 'Corner store', Amount: 5000, RequestedBy: staff.Cashier, ApprovedBy: staff[by], Reason: 'Repairs', BusinessDate: manilaToday(), ...more });
}

function bound(at) {
  return { allowed: at.allowed.bind(at), refused: at.refused.bind(at) };
}
