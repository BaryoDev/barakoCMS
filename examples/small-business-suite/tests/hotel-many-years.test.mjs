// What a hotel shows after years. A list that is cut off must never end up in a sum, and a sum of all years must not need all entries each time.
import test from 'node:test';
import assert from 'node:assert/strict';
import { guestLedger, customerAccounts } from '../web/parts/hotel/reports.mjs';
import { keepBillSums, keepSums } from '../web/parts/hotel/commands/bill-sums.mjs';
import { asCount, OldHotel, plainCount, watched } from './many-years.mjs';
import { Hotel, day } from './hotel-helper.mjs';

/** 700 stays of 30 nights, all paid, from three years ago until last week: 21,000 charges. Then four bills that are open. */
async function threeYears() {
  const old = await OldHotel.open();
  for (let i = 0; i < 700; i += 1) {
    const from = -1100 + Math.floor(i * 1.5);
    const booking = old.booking({ arrival: day(from), departure: day(from + 30) });
    for (let night = 0; night < 30; night += 1) old.charge(booking, day(from + night), 1000);
    old.pay(booking, day(from + 30), 30000);
  }
  const open = {
    staying: old.booking({ arrival: day(-1), departure: day(2), state: 'InHouse' }),
    left: old.booking({ arrival: day(-900), departure: day(-898), BalanceNote: 'Company pays later' }),
    noShow: old.booking({ made: day(-800), arrival: day(-790), departure: day(-788), state: 'NoShow' }),
    account: old.booking({ arrival: day(-700), departure: day(-699) }),
  };
  for (const night of [-1, 0, 1]) old.charge(open.staying, day(night), 1500, { made: day(-1) });
  old.charge(open.left, day(-900), 1200);
  old.pay(open.left, day(-900), 700);
  old.pay(open.noShow, day(-800), 400, { kind: 'Deposit' });
  old.charge(open.account, day(-700), 900);
  old.pay(open.account, day(-699), 900, { means: 'OnCredit' });
  old.pay(open.account, day(-600), 250, { kind: 'OnAccount' });
  await old.save();
  return { old, open };
}

test('With more than 20,000 charges the guest ledger still has every open bill, and no bill that is settled', async () => {
  const { old, open } = await threeYears();
  assert.ok((await old.store.list('folioLine')).length > 20000);
  const today = await guestLedger(old.store, { date: day(0) });
  // In house: two nights of 1,500.00 so far. Left with 1,200.00 less 700.00 open. A deposit of 400.00 kept from somebody who never came.
  assert.deepEqual(Object.fromEntries(today.rows.map((row) => [row.booking, [row.balance, row.depositHeld]])), { [open.staying]: [3000, 0], [open.left]: [500, 0], [open.noShow]: [0, 400] });
  assert.deepEqual(today.totals, { balance: 3500, depositHeld: 400 });
  // What was put on account is off the bill, and 900.00 less 250.00 is owed there.
  const accounts = await customerAccounts(old.store, { date: day(0) });
  assert.deepEqual(accounts.rows.flatMap((row) => row.stays.map((stay) => [stay.id, stay.owed])), [[open.account, 650]]);
  for (const n of [-1100, -899, -795, -400, -30, 1]) assert.deepEqual(asCount(await guestLedger(old.store, { date: day(n) })), await plainCount(old.store, day(n)), `day ${n}`);
});

test('Once the months are kept, a day needs only what was written around it', async () => {
  const { old } = await threeYears();
  await keepBillSums(old.store, old.hotel.ctx, day(0));
  assert.equal((await old.store.list('keptBalance', { where: { Part: 0 } })).length, 24);
  for (const n of [0, -1, -45, -200, -650]) {
    const store = watched(old.store);
    const found = await guestLedger(store, { date: day(n) });
    // 20 guests of 30 nights are in house at a time: a month has 600 charges, and the bills that are open are read whole.
    assert.ok(store.seen.entries < 3500, `day ${n}: ${store.seen.entries} entries`);
    assert.deepEqual(asCount(found), await plainCount(old.store, day(n)), `day ${n}`);
  }
  // Doing it again keeps nothing new.
  await keepBillSums(old.store, old.hotel.ctx, day(0));
  assert.equal((await old.store.list('keptBalance', { where: { Part: 0 } })).length, 24);
});

/** The same numbers every time. */
const dice = (seed) => { let x = seed; return (n) => { x = (x * 48271) % 2147483647; return x % n; }; };

/** A year of stays with everything that can leave money on a bill, at random. */
async function randomYear(seed) {
  const old = await OldHotel.open();
  const roll = dice(seed);
  const chance = (percent) => roll(100) < percent;
  for (let i = 0; i < 900; i += 1) {
    const from = -370 + roll(400);
    const nights = 1 + roll(chance(5) ? 60 : 5);
    const before = chance(40) ? roll(90) : 0;
    const state = chance(12) ? ['Cancelled', 'NoShow'][roll(2)] : from + nights <= 0 ? 'CheckedOut' : from <= 0 ? 'InHouse' : 'Reserved';
    const end = from + nights;
    const booking = old.booking({ made: day(from - before), arrival: day(from), departure: day(end), state, ended: day(Math.min(end, 0)) });
    let owed = 0;
    let deposit = 0;
    if (chance(35)) { deposit = 100 * (1 + roll(20)); old.pay(booking, day(Math.min(from - before, 0)), deposit, { kind: 'Deposit' }); }
    const gone = ['Cancelled', 'NoShow'].includes(state);
    for (let night = from; night < end; night += 1) {
      const price = 500 + roll(300000) / 100;
      const voided = gone || chance(6);
      old.charge(booking, day(night), price, { made: day(Math.min(from - before, 0)), ...(voided && { voided: day(Math.min(night + roll(20), 0)) }) });
      if (!voided) owed += Math.round(price * 100);
    }
    // Charged after the guest left, or for a room that was not used.
    if (chance(8)) { const fee = 100 + roll(900); old.charge(booking, day(Math.min(end + roll(60), 0)), fee, { Kind: 'Other' }); owed += fee * 100; }
    if (deposit && chance(70)) { const used = Math.min(deposit, Math.floor(owed / 100)); if (used > 0) { old.pay(booking, day(Math.min(end, 0)), used, { kind: 'DepositUse', means: 'FromDeposit' }); deposit -= used; owed -= used * 100; } }
    if (deposit && chance(60)) old.pay(booking, day(Math.min(end + roll(30), 0)), deposit, { kind: 'DepositReturn' });
    if (state !== 'Reserved' && owed > 0 && chance(90)) {
      const on = Math.min(end + (chance(10) ? roll(120) : 0), 0);
      const onCredit = chance(15);
      old.pay(booking, day(on), owed / 100, { means: onCredit ? 'OnCredit' : 'Cash', ...(chance(3) && { voided: true }) });
      if (onCredit && chance(60)) old.pay(booking, day(Math.min(on + roll(60), 0)), Math.ceil(owed / 200), { kind: 'OnAccount' });
      if (chance(5)) old.pay(booking, day(Math.min(on + roll(40), 0)), 50, { kind: 'Refund' });
    }
  }
  return old.save();
}

test('For a year of stays at random the ledger is the same as a plain count of everything, on any day, with and without kept months', async () => {
  for (const seed of [201, 7, 4242]) {
    const old = await randomYear(seed);
    const days = [-420, -364, -300, -211, -150, -99, -59, -31, -14, -2, 0, 9];
    const plain = await Promise.all(days.map((n) => plainCount(old.store, day(n))));
    assert.ok(plain[6].bills.length > 30, `seed ${seed}: ${plain[6].bills.length} open bills`);
    for (const [i, n] of days.entries()) assert.deepEqual(asCount(await guestLedger(old.store, { date: day(n) })), plain[i], `seed ${seed}, day ${n}`);
    await keepBillSums(old.store, old.hotel.ctx, day(0));
    assert.ok((await old.store.list('keptBalance', { where: { Part: 0 } })).length >= 12);
    for (const [i, n] of days.entries()) assert.deepEqual(asCount(await guestLedger(old.store, { date: day(n) })), plain[i], `seed ${seed}, day ${n}, months kept`);
  }
});

test('Something written or voided later on a day of a kept month is in the ledger at once', async () => {
  const old = await randomYear(99);
  await keepBillSums(old.store, old.hotel.ctx, day(0));
  const same = async (what) => { for (const n of [-100, -40, 0]) assert.deepEqual(asCount(await guestLedger(old.store, { date: day(n) })), await plainCount(old.store, day(n)), `${what}, day ${n}`); };
  await same('at first');
  const [found] = (await old.store.list('folioLine', { where: { BusinessDate: day(-120) }, state: 'Posted' }));
  await old.store.adopt({ put: [{ ...found, state: 'Voided', data: { ...found.data, VoidReason: 'Found out later', EndedOn: day(0) } }] });
  await same('after a void');
  old.pay(old.booking({ arrival: day(-119), departure: day(-118) }), day(-118), 777);
  await old.save();
  await same('after a payment that was entered late');
  // The months are kept anew, and the newest that fits is used.
  await keepBillSums(old.store, old.hotel.ctx, day(0));
  await same('kept again');
});

test('On a posted day the ledger says what the books have, and how much they differ', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 2 });
  await hotel.pay(booking, 500);
  const booksOf = async (n) => (await hotel.ledger(day(n))).books;
  assert.deepEqual(await booksOf(0), { posted: false });
  await hotel.do('postDay', { date: day(0) });
  // One night of 1,120.00 less 500.00 paid.
  assert.deepEqual(await booksOf(0), { posted: true, balance: 620, difference: 0 });
  assert.equal(await hotel.inBooks('1110', day(0)), 620);
  await hotel.nextDay(1);
  await hotel.do('postDay', { date: day(1) });
  assert.deepEqual(await booksOf(1), { posted: true, balance: 1740, difference: 0 });
  // Money taken on the first day and entered now is in neither day of the books: the first day has to be posted again.
  const [payment] = await hotel.store.list('payment');
  await hotel.store.adopt({ put: [{ ...payment, id: crypto.randomUUID(), data: { ...payment.data, Amount: 100 } }] });
  assert.deepEqual(await booksOf(0), { posted: false });
  assert.deepEqual(await booksOf(1), { posted: true, balance: 1740, difference: -100 });
  await hotel.do('postDay', { date: day(0) });
  assert.deepEqual(await booksOf(1), { posted: true, balance: 1640, difference: 0 });
});

test('Whoever may not read the books gets the ledger without them, and keeping sums never stops anybody', async () => {
  const old = await randomYear(5);
  const store = new Proxy(old.store, { get(target, name) {
    if (name === 'can') return (action, type) => !['journal', 'account'].includes(type) && target.can(action, type);
    if (name === 'batch') return async () => { throw new Error('The server is away.'); };
    return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
  } });
  const ledger = await guestLedger(store, { date: day(-10) });
  assert.equal(ledger.books, null);
  assert.deepEqual(asCount(ledger), await plainCount(old.store, day(-10)));
  await keepSums(store, old.hotel.ctx, day(0));
  assert.equal((await old.store.list('keptBalance')).length, 0);
});

test('A day posted by an earlier edition, under other words for the same amounts, is not posted again', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.pay(booking, 1120, { method: hotel.ids.OnCredit, approvedBy: hotel.ids.Owner, reason: 'Known' });
  await hotel.do('postDay', { date: day(0) });
  const [entry] = await hotel.store.list('journal');
  const Lines = entry.data.Lines.map((line) => ({ ...line, Memo: line.Memo.replace('Charged to account', 'On account') }));
  assert.ok(Lines.some((line) => line.Memo === 'On account'));
  await hotel.store.adopt({ put: [{ ...entry, data: { ...entry.data, Lines } }] });
  assert.equal((await hotel.do('postDay', { date: day(0) })).posted, false);
  assert.deepEqual((await hotel.ledger(day(0))).books, { posted: true, balance: 0, difference: 0 });
  // What is really new still goes to the books.
  await hotel.do('addCharge', { booking, kind: 'Other', description: 'Telephone', unitPrice: 112 });
  assert.equal((await hotel.do('postDay', { date: day(0) })).posted, true);
  assert.equal(await hotel.inBooks('1110', day(0)), 112);
});
