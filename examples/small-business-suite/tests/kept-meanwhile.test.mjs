// Somebody works while sums are added up. After every read in turn a sale, a void, a delivery or an entry of an earlier day comes in. What was kept must be
// right then, because nothing would ever correct it, and what is shown must be as it was before that entry or as it is after it.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as books from '../web/parts/books/reports.mjs';
import { costSums } from '../web/parts/construction/reports/cost-sums.mjs';
import { keepBillSums, openBills } from '../web/parts/hotel/commands/bill-sums.mjs';
import { mendKept, onHand } from '../web/parts/inventory/ledger.mjs';
import { levelId } from '../web/parts/inventory/commands/common.mjs';
import * as stock from '../web/parts/inventory/reports.mjs';
import { stockMovement } from '../web/parts/inventory/screens/data.mjs';
import * as till from '../web/parts/pos/reports.mjs';
import { keepBalances } from '../web/parts/shared/keep-balances.mjs';
import { keepSteps } from '../web/parts/shared/kept.mjs';
import { day as hotelDay } from './hotel-helper.mjs';
import { OldHotel, plainCount as billCount } from './many-years.mjs';
import { OldBusiness, TODAY, cents, day } from './old-business.mjs';
import { plainCount, shown } from './plain-count.mjs';

const [LATE, MONTH_END] = [day(-20), day(-14)];
const DATES = [MONTH_END, TODAY];
const byKey = (sums) => Object.fromEntries([...sums].filter(([, amount]) => amount !== 0).sort(([a], [b]) => (a < b ? -1 : 1)));

/** A shop with projects and books that still changes. Everything is saved at once, as one command does. */
class Working extends OldBusiness {
  static async open() {
    const shop = new Working();
    const place = shop.add('location', null, day(-400), { Name: 'Store' });
    shop.levels = ['Rice', 'Oil'].map((Name) => {
      const Item = shop.add('item', null, day(-400), { Code: Name, Name, Unit: 'piece', Price: 10, Kind: 'Goods', TrackStock: true });
      shop.add('stockLevel', 'Ready', day(-400), { Item, Location: place, Balance: 0, Value: 0, AverageCost: 5, Seq: 0 });
      return Object.assign(shop.entries.at(-1), { id: levelId(Item, place) }).id;
    });
    for (const [Code, Name, Kind, Normal] of [['1010', 'Cash', 'Asset', 'Debit'], ['3010', 'Capital', 'Equity', 'Credit']]) shop.add('account', null, day(-400), { Code, Name, Kind, Normal, Group: 'Sample' });
    shop.buyer = shop.customer('Sample', { CreditLimit: 100_000 });
    shop.seller = shop.supplier('Sample Goods');
    shop.project = shop.add('project', 'Ongoing', day(-400), { Number: 'P-1', Name: 'House', ClientName: 'Sample', Key: 'P-1' });
    for (const on of [-300, -100, -75, -45, -20, -14, -13, -2]) for (const name of ['deliver', 'sell', 'sell', 'pay', 'write']) shop[name](day(on));
    await shop.save();
    return shop;
  }

  /** Moves the goods of a level, whose next number the line gets. */
  move(qty, level = this.levels[this.entries.length % 2]) {
    const entry = structuredClone(this.entries.find(({ id }) => id === level));
    const { data } = entry;
    Object.assign(data, { Balance: data.Balance + qty, Value: data.Value + qty * 5, Seq: data.Seq + 1 });
    this.replace(entry);
    return { Item: data.Item, Location: data.Location, Level: level, StockQty: qty, StockValue: qty * 5, StockSeq: data.Seq, StockAfter: data.Balance, ValueAfter: data.Value };
  }

  changed = [];

  replace(entry) {
    this.entries = this.entries.map((one) => (one.id === entry.id ? entry : one));
    this.changed.push(entry);
  }

  async save() {
    await super.save();
    await this.store.adopt({ put: this.changed.splice(0) });
  }

  sell(on) { this.sale(on, 10, { Customer: this.buyer, credit: true, line: this.move(-1) }); }

  /** All of the oldest sale that is still open. */
  pay(on) {
    const paid = new Set(this.entries.filter(({ type, data }) => type === 'payment' && data.Settles).map(({ data }) => data.Sale));
    const { id } = this.entries.find((entry) => entry.type === 'sale' && entry.state === 'Completed' && entry.data.BusinessDate <= on && !paid.has(entry.id));
    this.payment(id, on, 10, { Customer: this.buyer, Seq: 2, Settles: 'Account' });
  }

  void(on) {
    const sale = this.entries.findLast(({ type, state, data }) => type === 'sale' && state === 'Completed' && data.BusinessDate === on);
    for (const entry of this.entries.filter(({ id, type, data }) => id === sale.id || (type === 'payment' && data.Sale === sale.id))) this.replace({ ...entry, state: 'Voided', data: { ...entry.data, VoidReason: 'Mistake' } });
    const { data: { Level } } = this.entries.find(({ type, data }) => type === 'saleLine' && data.Sale === sale.id);
    this.add('stockMove', null, on, { Kind: 'SaleVoid', BusinessDate: on, At: `${on}T06:00:00Z`, SourceId: sale.id, ...this.move(1, Level) });
  }

  deliver(on) {
    const Receipt = this.add('receipt', null, on, { Number: `D-${this.entries.length}`, Kind: 'Receipt', Supplier: this.seller, Location: 'x', BusinessDate: on, DueDate: on });
    this.add('receiptLine', null, on, { Receipt, Supplier: this.seller, BusinessDate: on, Unit: 'piece', Factor: 1, Qty: 9, UnitCost: 5, LineTotal: 45, NetCost: 45, InputVat: 0, ...this.move(9) });
  }

  write(on) {
    this.add('journal', null, on, { Number: `J-${this.entries.length}`, BusinessDate: on, Period: on.slice(0, 7), Key: `manual:${this.entries.length}`, Origin: 'Manual', Description: 'Sample', Lines: [{ Account: '1010', Debit: 7, Credit: 0 }, { Account: '3010', Debit: 0, Credit: 7 }] });
    this.add('projectCost', null, on, { Project: this.project, Kind: 'Material', BusinessDate: on, Period: on.slice(0, 7), Description: 'Sample', Cost: 3, Amount: 3, Paid: 3, PaidFrom: 'Cash', Qty: 1, Unit: 'lot', Rate: 3 });
  }

  /** What there must be before `work` can be done, so that as many sales stay open as there were. */
  async prepare({ names, on }) {
    const [name, ...others] = names;
    const first = { void: 'sell', pay: 'sell', sell: 'pay' }[name];
    if (first && others.length === 0) await this.work({ names: [first], on });
  }

  /** What people save at one moment, all of it on one day. */
  async work({ names, on }) {
    for (const name of names) this[name](on);
    await this.save();
  }

  async forget(until = () => true) {
    const kept = await this.store.list('keptBalance', { limit: Infinity });
    await this.store.adopt({ remove: kept.filter(({ data }) => until(data.Until)).map(({ id }) => id) });
  }

  sums(type, date) { return this.entries.filter((entry) => entry.type === type && entry.data.BusinessDate <= date).length; }
}

const ANY = ['sell', 'pay', 'deliver', 'write'];
const VOIDS = [TODAY, LATE].map((on) => ({ names: ['void'], on }));
const WORK = [{ names: ANY, on: TODAY }, { names: ANY, on: LATE }, ...VOIDS];
const ONE_BY_ONE = [...ANY.flatMap((name) => [TODAY, LATE].map((on) => ({ names: [name], on }))), ...VOIDS];
const words = ({ names, on }) => `${names.join(', ')} of ${on}`;

/** `store` in which `work` is done once, after read number `after`. */
function disturbed(store, after, work) {
  const seen = { reads: 0, isDone: false };
  const once = async (found) => {
    if (seen.reads++ === after) { seen.isDone = true; await work(); }
    return found;
  };
  const other = new Proxy(store, { get(target, name) {
    if (name === 'seen') return seen;
    if (name === 'list' || name === 'get') return async (...asked) => once(await target[name](...asked));
    return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
  } });
  return other;
}

/** Does `ask` again and again, with work after the first read, after the second and so on until it reads no more, or `most` times. Gives how many reads there were. */
async function afterEveryRead(store, work, ask, most = 200) {
  for (let after = 0; after < most; after += 1) {
    const watching = disturbed(store, after, work);
    await ask(watching, after);
    if (!watching.seen.isDone) return after;
  }
  return most;
}

async function balancesOf(shop, date) {
  const { rows } = await books.trialBalance(shop.store, { to: date });
  return byKey(rows.map((row) => [row.code, cents(row.debit) - cents(row.credit)]));
}

async function allIsRight(shop, message) {
  const { store, ctx } = shop;
  for (const date of DATES) {
    assert.deepEqual(await shown(store, ctx, date), plainCount(shop.entries, date), `${message}, ${date}`);
    const written = 700 * shop.sums('journal', date);
    assert.deepEqual(await balancesOf(shop, date), { 1010: written, 3010: -written }, `${message}, books of ${date}`);
  }
  assert.equal((await costSums(store)).reduce((sum, row) => sum + row.cost.toNumber(), 0), 3 * shop.sums('projectCost', TODAY), message);
}

/** The hotel has a test of its own below. */
const withoutHotel = (store) => new Proxy(store, { get(target, name) {
  if (name === 'definition') return (type) => (type === 'booking' ? undefined : target.definition(type));
  return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
} });
const keepShop = (store, ctx, date) => keepBalances(withoutHotel(store), ctx, date);

const SUMS = ['journal', 'projectCosts', 'receiptTotals', 'stock', 'tillAccounts'];
const keptOf = async (store) => (await store.list('keptBalance', { where: { Part: 0 } })).map(({ data }) => data.Of);

test('A balance that was kept while somebody worked is right, whatever came in after which read', async () => {
  for (const before of ['nothing', 'an earlier month', 'a later month']) {
    for (const work of before === 'nothing' ? WORK : WORK.slice(0, 2)) {
      const shop = await Working.open();
      let [least, reads] = [SUMS, 0];
      await afterEveryRead(shop.store, () => shop.work(work), async (watching, after) => {
        await shop.forget();
        await shop.prepare(work);
        if (before === 'an earlier month') await keepShop(shop.store, shop.ctx, day(-50));
        if (before === 'a later month') await keepShop(shop.store, shop.ctx, day(20));
        await keepShop(watching, shop.ctx, TODAY);
        reads = after;
        if (watching.seen.isDone) await allIsRight(shop, `${words(work)} after read ${after}, ${before} kept before`);
        const kept = await keptOf(shop.store);
        least = least.filter((name) => kept.includes(name));
      });
      assert.ok(reads > 30 && reads < 200, `${reads} reads`);
      assert.deepEqual(least, SUMS, 'one entry in between is no reason to keep nothing');
    }
  }
});

test('Nothing is kept while something comes in at every try, and it is kept the next time', async () => {
  const shop = await Working.open();
  const busy = new Proxy(shop.store, { get(target, name) {
    if (name === 'list') return async (type, asked) => { const found = await target.list(type, asked); if (type === 'stockLevel') await shop.work({ names: ['sell'], on: TODAY }); return found; };
    return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
  } });
  await keepShop(busy, shop.ctx, TODAY);
  assert.deepEqual((await keptOf(shop.store)).sort(), SUMS.filter((name) => name !== 'stock'));
  await keepShop(shop.store, shop.ctx, TODAY);
  assert.deepEqual((await keptOf(shop.store)).sort(), SUMS);
  await allIsRight(shop, 'kept the next time');
});

const levelSums = (rows) => ({ qty: byKey(rows.map((row) => [row.level.id, cents(row.qty.toNumber())])), value: byKey(rows.map((row) => [row.level.id, cents(row.value.toNumber())])) });
const countLevels = (shop, date) => { const { qty, value } = plainCount(shop.entries, date); return { qty, value }; };
const itemOf = (shop, level) => shop.entries.find(({ id }) => id === level).data.Item;

/** The numbers of the papers on a stock card are read one by one, and there are more of them after every round. */
const FIRST_READS = 50;

/** Each look: what a person sees, and the same from a plain count of all entries. */
const LOOKS = {
  'stock of an earlier day': [(store) => onHand(store, { date: MONTH_END }).then(levelSums), (shop) => countLevels(shop, MONTH_END)],
  'stock of a day after the month': [(store) => onHand(store, { date: day(-10) }).then(levelSums), (shop) => countLevels(shop, day(-10))],
  'stock before the month': [(store) => onHand(store, { date: day(-30) }).then(levelSums), (shop) => countLevels(shop, day(-30))],
  'movement of the stock': [async (store) => byKey((await stockMovement(store, { from: day(-13), to: '2999-12-31' })).rows.flatMap((row) => [[`${row.id} start`, row.start], [`${row.id} end`, row.end], [`${row.id} value`, row.value]])), (shop) => {
    const [first, last] = [plainCount(shop.entries, MONTH_END), plainCount(shop.entries, TODAY)];
    return byKey(shop.levels.flatMap((level) => { const id = itemOf(shop, level); return [[`${id} start`, (first.qty[level] ?? 0) / 100], [`${id} end`, (last.qty[level] ?? 0) / 100], [`${id} value`, (last.value[level] ?? 0) / 100]]; }));
  }],
  'stock card': [async (store, shop) => { const level = shop.entries.find(({ id }) => id === shop.levels[0]).data; const card = await stock.stockCard(store, { item: level.Item, location: level.Location, from: day(-13) }); return [card.opening.qty, card.closing.qty]; },
    (shop) => [MONTH_END, TODAY].map((date) => (plainCount(shop.entries, date).qty[shop.levels[0]] ?? 0) / 100)],
  'check of the stock': [async (store) => (await stock.checkStock(store)).rows, () => []],
  payables: [async (store, { ctx }) => (await stock.payables(store, { date: TODAY }, ctx)).rows.map((row) => cents(row.total)), (shop) => Object.values(plainCount(shop.entries, TODAY).payable)],
  'payables of an earlier day': [async (store, { ctx }) => (await stock.payables(store, { date: day(-30) }, ctx)).rows.map((row) => cents(row.total)), (shop) => Object.values(plainCount(shop.entries, day(-30)).payable)],
  receivables: [async (store, { ctx }) => (await till.receivables(store, { date: TODAY }, ctx)).rows.map((row) => cents(row.total)), (shop) => Object.values(plainCount(shop.entries, TODAY).owed)],
  'receivables of an earlier day': [async (store, { ctx }) => (await till.receivables(store, { date: day(-30) }, ctx)).rows.map((row) => cents(row.total)), (shop) => Object.values(plainCount(shop.entries, day(-30)).owed)],
  'trial balance': [(store) => balancesOf({ store }, day(-30)), (shop) => { const sum = 700 * shop.sums('journal', day(-30)); return { 1010: sum, 3010: -sum }; }],
  'costs of projects': [async (store) => (await costSums(store)).map((row) => row.cost.toNumber()), (shop) => [3 * shop.sums('projectCost', TODAY)]],
};

for (const [name, [look, count]] of Object.entries(LOOKS)) {
  test(`One look at the ${name} while somebody works shows what was there before or after`, async () => {
    for (const isKept of [false, true]) {
      for (const work of ONE_BY_ONE) {
        const shop = await Working.open();
        const reads = await afterEveryRead(shop.store, () => shop.work(work), async (watching, after) => {
          await shop.forget();
          await shop.prepare(work);
          if (isKept) await keepShop(shop.store, shop.ctx, TODAY);
          const before = count(shop);
          const found = await look(watching, shop);
          const right = [before, count(shop)].map((one) => JSON.stringify(one));
          assert.ok(right.includes(JSON.stringify(found)), `${words(work)} after read ${after}${isKept ? ', with a kept month' : ''}: ${JSON.stringify(found)} is not one of ${right.join(' and ')}`);
        }, FIRST_READS);
        assert.ok(reads >= 1);
      }
    }
  });
}

test('A kept balance that is wrong is found out by the movements since, counted again in full and replaced', async () => {
  const shop = await Working.open();
  const { store, ctx } = shop;
  await keepShop(store, ctx, TODAY);
  const [head] = (await store.list('keptBalance', { where: { Of: 'stock', Part: 0 } }));
  const [rows] = (await store.list('keptBalance', { where: { Key: head.data.Key } })).filter(({ data }) => data.Part === 1).map(({ data }) => data.Rows);
  assert.equal(rows.length, 2);
  await shop.forget();
  await store.batch(keepSteps(ctx, { of: 'stock', until: MONTH_END, counts: head.data.Counts, rows: rows.map((row, i) => (i === 0 ? { ...row, Qty: row.Qty + 1 } : row)) }));
  assert.notDeepEqual(levelSums(await onHand(store, { date: MONTH_END })), countLevels(shop, MONTH_END), 'nothing says so when only that day is asked for');
  const { rows: moved } = await stockMovement(store, { from: day(-13), to: '2999-12-31' });
  assert.deepEqual(moved.map((row) => [row.id, row.end * 100]).sort(), shop.levels.map((level) => [itemOf(shop, level), plainCount(shop.entries, TODAY).qty[level]]).sort());
  assert.deepEqual(levelSums(await onHand(store, { date: MONTH_END })), countLevels(shop, MONTH_END));
  assert.equal((await store.list('keptBalance', { where: { Of: 'stock', Part: 0 } })).length, 2);
  assert.equal(await mendKept(store, MONTH_END), false, 'the new one is right');
});

test('The sums of the bills of a hotel are right when something came in while they were added up', async () => {
  const until = hotelDay(-14);
  for (const [what, on] of [['charge', -20], ['charge', -100], ['void', -40], ['pay', -45], ['pay', 0]]) {
    const old = await OldHotel.open();
    const today = hotelDay(0);
    const bookings = [-120, -70, -45, -21].map((from) => {
      const booking = old.booking({ arrival: hotelDay(from), departure: hotelDay(from + 3) });
      for (const night of [0, 1, 2]) old.charge(booking, hotelDay(from + night), 1000);
      old.pay(booking, hotelDay(from + 3), 2500);
      return booking;
    });
    await old.save();
    const work = async () => {
      if (what === 'charge') old.charge(bookings[3], hotelDay(on), 100);
      if (what === 'pay') old.pay(bookings[2], hotelDay(on), 10);
      if (what === 'void') {
        const line = (await old.store.list('folioLine', { limit: Infinity })).find((entry) => entry.state === 'Posted' && entry.data.Booking === bookings[2]) ?? null;
        if (line) await old.store.adopt({ put: [{ ...line, state: 'Voided', data: { ...line.data, VoidReason: 'Mistake', EndedOn: line.data.BusinessDate } }] });
      }
      await old.save();
    };
    /** Every bill with something open, as the sums say it and as all its entries do. */
    const summed = async (store, date) => [...await openBills(store, date)].map(([id, { balance, deposit }]) => [id, [cents(balance.toNumber()), cents(deposit.toNumber())]]).sort(([a], [b]) => (a < b ? -1 : 1));
    const counted = async (date) => (await billCount(old.store, date)).bills;
    for (const earlier of [false, true]) {
      const reads = await afterEveryRead(old.store, work, async (watching, after) => {
        await old.store.adopt({ remove: (await old.store.list('keptBalance', { limit: Infinity })).map(({ id }) => id) });
        if (earlier) await keepBillSums(old.store, old.hotel.ctx, hotelDay(-50));
        await keepBillSums(watching, old.hotel.ctx, today);
        for (const date of [hotelDay(-60), until, today]) assert.deepEqual(await summed(old.store, date), await counted(date), `${what} of ${on} after read ${after}, ${date}`);
      });
      assert.ok(reads > 5, `${reads} reads`);
    }
    // One look at a day before the month that is kept: what came since is taken off.
    const looks = await afterEveryRead(old.store, work, async (watching, after) => {
      await old.store.adopt({ remove: (await old.store.list('keptBalance', { limit: Infinity })).map(({ id }) => id) });
      await keepBillSums(old.store, old.hotel.ctx, today);
      const before = await counted(hotelDay(-60));
      const bills = await summed(watching, hotelDay(-60));
      const right = [before, await counted(hotelDay(-60))].map((one) => JSON.stringify(one));
      assert.ok(right.includes(JSON.stringify(bills)), `${what} of ${on} after read ${after}: ${JSON.stringify(bills)} is not one of ${right.join(' and ')}`);
    });
    assert.ok(looks > 5, `${looks} reads`);
  }
});
