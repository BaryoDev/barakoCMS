// What a shop shows after years. A sum of all years never needs all entries each time, and a list that is cut off never ends up in a sum or in a yes or no.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as till from '../web/parts/pos/reports.mjs';
import * as stock from '../web/parts/inventory/reports.mjs';
import { onHand } from '../web/parts/inventory/ledger.mjs';
import { activity } from '../web/parts/shared/activity.mjs';
import { owedOnAccount } from '../web/parts/shared/credit.mjs';
import { keepBalances } from '../web/parts/shared/keep-balances.mjs';
import { owedAccount, owedAccounts } from '../web/parts/shared/owed.mjs';
import { OldBusiness, TODAY, cents, day, dice } from './old-business.mjs';
import { plainCount, shown } from './plain-count.mjs';
import { watched } from './many-years.mjs';

const LONG = 5_300;

function goods(old, { Balance, Value, Seq }) {
  old.place ??= old.add('location', null, day(-4000), { Name: 'Store' });
  const item = old.add('item', null, day(-4000), { Code: `T-${old.entries.length}`, Name: `Goods ${old.entries.length}`, Unit: 'piece', Price: 10, Kind: 'Goods' });
  const level = old.add('stockLevel', 'Ready', day(-4000), { Item: item, Location: old.place, Balance, Value, AverageCost: 5, Seq });
  return { item, level, move: (StockQty, StockSeq, StockValue = StockQty * 5) => ({ Item: item, Location: old.place, Level: level, StockQty, StockValue, StockSeq, StockAfter: 0, ValueAfter: 0 }) };
}

function delivery(old, on, Supplier, amount, move, { ReturnOf } = {}) {
  const receipt = old.add('receipt', null, on, { Number: `D-${old.entries.length}`, Kind: ReturnOf ? 'Return' : 'Receipt', Supplier, Location: old.place, BusinessDate: on, ...(!ReturnOf && { DueDate: day(30) }) });
  old.add('receiptLine', null, on, { Receipt: receipt, ReturnOf, Supplier, BusinessDate: on, Unit: 'piece', Factor: 1, Qty: Math.sign(amount), UnitCost: Math.abs(amount), LineTotal: amount, NetCost: amount, InputVat: 0, ...move });
  return receipt;
}

const payBill = (old, on, Supplier, Amount, more = {}, state = 'Posted') => old.add('supplierPayment', state, on, { Supplier, MethodKind: 'Cash', Amount, Seq: old.entries.length, BusinessDate: on, PaidAt: `${on}T05:00:00Z`, ...(state === 'Voided' && { VoidReason: 'Mistake' }), ...more });

/** More sales on account than a list used to hold, all paid but the oldest, more deliveries than that as well, and an old layaway. */
async function longYears() {
  const old = new OldBusiness();
  const cola = goods(old, { Balance: 50, Value: 250, Seq: 2 * LONG });
  const Customer = old.customer('Sample', { CreditLimit: 1000 });
  const Supplier = old.supplier('Sample Goods');
  const layaway = old.add('sale', 'Open', day(-900), { Kind: 'Layaway', Customer, Shift: old.shift, Cashier: 'Joy', BusinessDate: day(-900), OpenedAt: `${day(-900)}T02:00:00Z`, PickUpBy: day(-870), Basket: { lines: [{ item: cola.item, qty: 3 }], total: 30 } });
  old.payment(layaway, day(-900), 12, { Customer, Kind: 'Deposit' });
  for (let i = 0; i < LONG; i += 1) {
    const on = day(-800 + Math.floor(i / 7));
    const sale = old.sale(on, i === 0 ? 990 : 10, { Customer, credit: true, line: cola.move(-1, 2 * i + 2) });
    if (i > 0) old.payment(sale, on, 10, { Customer, Seq: 2, Settles: 'Account' });
    const receipt = delivery(old, on, Supplier, 5, cola.move(1, 2 * i + 1));
    if (i > 0) payBill(old, on, Supplier, 5, { Receipt: receipt });
  }
  await old.save();
  return Object.assign(old, { Customer, Supplier, layaway });
}

test('With more than 5,000 sales on account and as many deliveries, what is open is still found, however old it is', async () => {
  const old = await longYears();
  const { store, ctx, Customer } = old;
  assert.ok((await store.list('receiptLine')).length > 5000);
  const credit = await till.customerCredit(store, { customer: Customer });
  assert.deepEqual([credit.owed, credit.left], [990, 10]);
  const { rows } = await till.receivables(store, { date: TODAY }, ctx);
  assert.deepEqual(rows.map(({ customer, total, sales }) => [customer, total, sales.length]), [[Customer, 990, 1]]);
  const [account] = (await owedAccounts(store, { date: TODAY }, ctx)).rows;
  assert.deepEqual([account.id, account.owed, account.left], [Customer, 990, 10]);
  assert.deepEqual((await till.layaways(store)).rows.map(({ id, paid, left }) => [id, paid, left]), [[old.layaway, 12, 18]]);
  // Each day one came in for one that went out.
  const [level] = await onHand(store, { date: day(-795) });
  assert.deepEqual([level.qty.toNumber(), level.value.toNumber()], [50, 250]);
  const owed = await stock.payables(store, { date: TODAY }, ctx);
  assert.deepEqual(owed.rows.map(({ supplier, total, bills }) => [supplier, total, bills.length]), [[old.Supplier, 5, 1]]);
});

test('A ticket of long ago that was dropped yesterday is on the list of yesterday, after more than 20,000 later sales', async () => {
  const old = new OldBusiness();
  const Customer = old.customer('Sample');
  const ticket = { Shift: old.shift, Cashier: 'Joy', OpenedAt: `${day(-100)}T02:00:00Z` };
  const dropped = old.add('sale', 'Cancelled', day(-100), { ...ticket, Kind: 'Sale', Customer, Label: 'Table 7', BusinessDate: day(-100), EndReason: 'Changed their mind', Basket: { lines: [], total: 700 } });
  Object.assign(old.entries.find(({ id }) => id === dropped), { updatedAt: `${day(-1)}T03:00:00.000Z` });
  for (let i = 0; i < 20_100; i += 1) old.add('sale', 'Completed', day(-80 + Math.floor(i / 300)), { ...ticket, Kind: 'Sale', BusinessDate: day(-80 + Math.floor(i / 300)), CompletedAt: `${day(-80)}T02:00:00Z`, Total: 1, Tenders: 1 });
  const { rows } = await activity(await old.onServer(), { from: day(-1), to: day(-1) });
  assert.ok(rows.some((row) => /Changed their mind/.test(JSON.stringify(row))), JSON.stringify(rows));
});

/** A year with everything that can leave money open, at random. */
async function randomYear(seed) {
  const old = new OldBusiness();
  const roll = dice(seed);
  const chance = (percent) => roll(100) < percent;
  const kinds = Array.from({ length: 6 }, () => ({ ...goods(old, { Balance: 0, Value: 0, Seq: 0 }), qty: 0, value: 0, seq: 0 }));
  const take = (qty) => {
    const one = kinds[roll(kinds.length)];
    const value = qty * (1 + roll(700) / 100);
    Object.assign(one, { qty: one.qty + qty, value: Math.round((one.value + value) * 100) / 100, seq: one.seq + 1 });
    return one.move(qty, one.seq, Math.round(value * 100) / 100);
  };
  const customers = Array.from({ length: 7 }, (_, i) => old.customer(`Customer ${i}`, { CreditLimit: 5000 }));
  const suppliers = Array.from({ length: 4 }, (_, i) => old.supplier(`Supplier ${i}`));
  const [bills, billed] = [[], []];
  const back = (sale, on) => {
    const total = 1 + roll(sale.left);
    const slip = old.add('sale', 'Completed', on, { Kind: 'Return', ReturnOf: sale.id, Customer: sale.Customer, Shift: old.shift, Cashier: 'Joy', BusinessDate: on, OpenedAt: `${on}T02:00:00Z`, CompletedAt: `${on}T02:00:00Z`, Total: -total });
    old.saleLine(slip, on, -total, take(1));
    old.payment(slip, on, total, { Customer: sale.Customer, Kind: 'Refund', Means: 'OnCredit' });
    sale.left -= total;
  };
  for (let n = -380; n <= 0; n += 1) {
    const on = day(n);
    for (let i = roll(4); i > 0; i -= 1) {
      const [Customer, total, credit] = [customers[roll(7)], 10 + roll(500), chance(60)];
      const state = chance(8) ? 'Voided' : 'Completed';
      const id = old.sale(on, total, { Customer, credit, state, line: take(-1 - roll(3)) });
      if (credit && state === 'Completed') bills.push({ id, Customer, left: total, seq: 1 });
    }
    if (chance(5)) old.add('sale', chance(40) ? 'Open' : 'Cancelled', on, { Kind: 'Layaway', Customer: customers[0], Shift: old.shift, Cashier: 'Joy', BusinessDate: on, OpenedAt: `${on}T02:00:00Z`, PickUpBy: day(n + 30), Basket: { lines: [], total: 100 }, ...{ EndReason: undefined } });
    for (let i = roll(3); i > 0 && bills.length > 0; i -= 1) {
      const sale = bills[roll(bills.length)];
      if (sale.left === 0) continue;
      if (chance(10)) { back(sale, on); continue; }
      const amount = chance(60) ? sale.left : 1 + roll(sale.left);
      const isVoid = chance(10);
      // An earlier edition did not write that a payment settles an account.
      old.payment(sale.id, on, amount, { Customer: sale.Customer, Seq: ++sale.seq, state: isVoid ? 'Voided' : 'Posted', ...(n > -200 && { Settles: 'Account' }) });
      if (!isVoid) sale.left -= amount;
    }
    if (chance(40)) {
      const Supplier = suppliers[roll(4)];
      billed.push({ Supplier, id: delivery(old, on, Supplier, 100 + roll(900), take(1 + roll(20))) });
    }
    if (chance(8) && billed.length > 0) delivery(old, on, billed.at(-1).Supplier, -1 - roll(99), take(-1), { ReturnOf: 'a-line' });
    if (chance(35) && billed.length > 0) {
      const bill = billed[roll(billed.length)];
      payBill(old, on, bill.Supplier, 1 + roll(700), chance(60) ? { Receipt: bill.id } : {}, chance(10) ? 'Voided' : 'Posted');
    }
    if (chance(20)) old.add('stockMove', null, on, { Kind: 'Adjust', BusinessDate: on, At: `${on}T06:00:00Z`, Reason: 'Damaged', ...take(chance(50) ? -1 : 1) });
  }
  for (const { level, qty, value, seq } of kinds) Object.assign(old.entries.find(({ id }) => id === level).data, { Balance: qty, Value: value, AverageCost: 1, Seq: seq });
  for (const entry of old.entries) if (entry.state === 'Cancelled') entry.data.EndReason = 'Did not come';
  await old.save();
  return Object.assign(old, { customers, suppliers });
}

const DAYS = [0, -1, -13, -14, -45, -200, -379];

test('Every sum equals a plain count of all entries, with lists of any length, before and after months are kept', async () => {
  for (const seed of [11, 90_001]) {
    const old = await randomYear(seed);
    const { store, ctx } = old;
    const short = await old.copy({ listCap: 40 });
    const right = new Map(DAYS.map((n) => [n, plainCount(old.entries, day(n))]));
    assert.ok(Object.keys(right.get(0).owed).length >= 5 && Object.keys(right.get(0).payable).length >= 3 && Object.keys(right.get(-200).value).length === 6);
    for (const n of DAYS) for (const one of [store, short]) assert.deepEqual(await shown(one, ctx, day(n)), right.get(n), `seed ${seed}, day ${n}`);
    for (const month of [-300, -100, 0]) await keepBalances(store, ctx, day(month));
    const kept = (await store.list('keptBalance', { where: { Part: 0 } })).map(({ data }) => data.Of);
    for (const what of ['stock', 'receiptTotals', 'tillAccounts']) assert.equal(kept.filter((one) => one === what).length, 3, what);
    for (const n of DAYS) assert.deepEqual(await shown(store, ctx, day(n)), right.get(n), `seed ${seed}, day ${n}, kept`);
    for (const customer of old.customers) {
      const { account } = await owedAccount(short, { id: customer, date: TODAY }, ctx);
      assert.equal(cents(account.owed), right.get(0).owed[customer] ?? 0);
      assert.equal(cents(String((await owedOnAccount(store, customer)).owed)), right.get(0).owed[customer] ?? 0);
      const statement = await till.customerStatement(short, { customer, from: day(-60), to: TODAY });
      assert.equal(cents(statement.closing), right.get(0).owed[customer] ?? 0);
      assert.equal(cents(statement.opening), right.get(-45) && plainCount(old.entries, day(-61)).owed[customer] || 0);
    }
    for (const supplier of old.suppliers) assert.equal(cents((await stock.supplierStatement(store, { supplier, from: day(-30), to: TODAY })).closing), right.get(0).payable[supplier] ?? 0);
  }
});

test('Something entered or voided in a month that was kept is in every sum at once, and that month is kept again', async () => {
  const old = await randomYear(77);
  const { store, ctx } = old;
  for (const month of [-300, -100, 0]) await keepBalances(store, ctx, day(month));
  const [Customer, Supplier] = [old.customers[1], old.suppliers[1]];
  const line = old.entries.find(({ type }) => type === 'saleLine').data;
  old.sale(day(-150), 333, { Customer, credit: true, line: { Item: line.Item, Location: line.Location, Level: line.Level, StockQty: -2, StockValue: -7, StockSeq: 9999, StockAfter: 0, ValueAfter: 0 } });
  delivery(old, day(-150), Supplier, 444, { Item: line.Item, Location: line.Location, Level: line.Level, StockQty: 3, StockValue: 9, StockSeq: 10_000, StockAfter: 0, ValueAfter: 0 });
  const level = old.entries.find(({ id }) => id === line.Level);
  const payment = old.entries.find(({ type, state, data }) => type === 'payment' && state === 'Posted' && data.Settles && data.BusinessDate < day(-110));
  Object.assign(payment, { state: 'Voided', data: { ...payment.data, VoidReason: 'Bounced' } });
  Object.assign(level.data, { Seq: 10_000, Balance: level.data.Balance + 1, Value: Math.round((level.data.Value + 2) * 100) / 100 });
  await store.adopt({ put: [level, payment] });
  await old.save();
  for (const n of DAYS) assert.deepEqual(await shown(store, ctx, day(n)), plainCount(old.entries, day(n)), `day ${n}`);
  const count = async () => (await store.list('keptBalance', { where: { Part: 0 } })).length;
  const before = await count();
  for (const month of [-100, 0]) await keepBalances(store, ctx, day(month));
  assert.ok(await count() > before);
  const again = await count();
  await keepBalances(store, ctx, day(0));
  assert.equal(await count(), again);
  for (const n of DAYS) assert.deepEqual(await shown(store, ctx, day(n)), plainCount(old.entries, day(n)), `day ${n}, kept again`);
});

test('Once a month is kept, what is owed and what is in stock take only the entries since', async () => {
  const old = await longYears();
  await keepBalances(old.store, old.ctx, TODAY);
  for (const [name, read, most] of [
    ['receivables', (store) => till.receivables(store, { date: TODAY }, old.ctx), 100], ['stock value', (store) => onHand(store, { date: day(-14) }), 100], ['layaways', (store) => till.layaways(store), 500],
  ]) {
    const store = watched(old.store);
    await read(store);
    assert.ok(store.seen.entries < most, `${name}: ${store.seen.entries} entries`);
  }
});

test('Who may not keep balances, or has a server without them, gets the same figures', async () => {
  const old = await randomYear(5);
  const right = plainCount(old.entries, day(-14));
  const before = async () => (await old.store.list('keptBalance')).length;
  old.store.user = { id: 'u-clerk', name: 'Carlo', roles: ['Stock clerk'] };
  await keepBalances(old.store, { ...old.ctx, user: old.store.user }, TODAY);
  old.store.user = old.ctx.user;
  assert.equal(await before(), 0);
  const without = new Proxy(old.store, { get(target, name) {
    if (name === 'definition') return (type) => (type === 'keptBalance' ? undefined : target.definition(type));
    if (name === 'list') return (type, options) => { assert.notEqual(type, 'keptBalance'); return target.list(type, options); };
    return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
  } });
  await keepBalances(without, old.ctx, TODAY);
  assert.equal(await before(), 0);
  assert.deepEqual(await shown(without, old.ctx, day(-14)), right);
});
