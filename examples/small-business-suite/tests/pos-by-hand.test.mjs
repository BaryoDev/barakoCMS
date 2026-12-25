// What the store refuses when somebody at the till writes the entries by hand, without the screens.
import test from 'node:test';
import assert from 'node:assert/strict';
import { inTurn } from '../web/parts/shared/turns.mjs';
import { owedOnAccount } from '../web/parts/shared/credit.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { Hotel } from './hotel-helper.mjs';
import { PEOPLE, openShop, refuses } from './pos-helper.mjs';

const id = () => crypto.randomUUID();
const FITS = /way to pay does not fit/;
const step = (entry, transition, data) => ({ op: 'transition', id: entry, transition, data });

async function shopWith(more) {
  const shop = await openShop({ goods: { fan: { price: 1120, cost: 700, opening: 10 } }, ...more });
  shop.send = (steps, bills = []) => {
    shop.store.user = shop.user;
    return shop.store.batch(inTurn({ id }, { bills, shifts: [shop.shift] }, steps), { key: id() });
  };
  let place = 100;
  shop.money = (data) => ({ op: 'create', contentType: 'payment', id: id(), data: {
    Kind: 'Payment', MethodKind: 'Cash', Method: shop.methods[data.MethodKind ?? 'Cash'], Amount: 1120, Shift: shop.shift, BusinessDate: shop.day, PaidAt: shop.clock.now.toISOString(), Seq: place++, ...data,
  } });
  shop.buyer = async (limit) => shop.add('customer', { LastName: 'Cruz', FirstName: 'Lea', CreditLimit: limit });
  return shop;
}

test('An account is not paid off on credit, and nothing more is put on a finished sale', async () => {
  const shop = await shopWith();
  const customer = await shop.buyer(5000);
  const { id: sale } = await shop.sell([shop.line('fan', 1)], { customer, payments: [shop.pay('OnCredit')] });
  const paid = (data) => shop.send([shop.money({ MethodKind: 'OnCredit', Customer: customer, ...data })], [sale, customer]);
  await refuses(paid({ Kind: 'OnAccount', Sale: sale }), /sale is finished/);
  await refuses(paid({ Kind: 'OnAccount' }), FITS);
  await refuses(paid({ Kind: 'Payment' }), /booking or the sale/);
  assert.equal((await owedOnAccount(shop.store, customer)).owed.toNumber(), 1120);
  await shop.run(till.collect, { customer, method: shop.methods.Cash, amount: 1120 });
  assert.equal((await owedOnAccount(shop.store, customer)).owed.toNumber(), 0);
});

test('A deposit is money received now, never credit, and always for a layaway or a booking', async () => {
  const shop = await shopWith();
  const customer = await shop.buyer(100);
  const { id: sale } = await shop.run(till.startLayaway, { lines: [shop.line('fan', 1)], customer, deposit: shop.pay('Cash', 200) });
  const deposit = (data) => shop.send([shop.money({ Kind: 'Deposit', Customer: customer, ...data })], [sale, customer]);
  await refuses(deposit({ MethodKind: 'OnCredit', Sale: sale }), FITS);
  await refuses(deposit({ MethodKind: 'OnCredit' }), FITS);
  await refuses(deposit({ Amount: 5 }), /booking or the sale/);
  await deposit({ Amount: 5, Sale: sale });
});

test('A layaway with money on it is not cancelled before the money is given back', async () => {
  const shop = await shopWith();
  const { id: sale } = await shop.run(till.startLayaway, { lines: [shop.line('fan', 1)], customer: await shop.buyer(), deposit: shop.pay('Cash', 200) });
  await refuses(shop.send([step(sale, 'Cancel', { EndReason: 'By hand' })]), /200(\.00)? was paid on this/);
  await shop.run(till.cancelLayaway, { sale, reason: 'Changed their mind', approvedBy: shop.staff.Supervisor, refunds: [shop.pay('Cash', 200)] });
  assert.equal((await shop.entry(sale)).state, 'Cancelled');
});

test('A sale counts as returned only when all of it came back', async () => {
  const shop = await shopWith();
  const { id: sale } = await shop.sell([shop.line('fan', 2)]);
  await refuses(shop.send([step(sale, 'MarkReturned')]), /not all of this sale was brought back/i);
  const [line] = await shop.rows('saleLine', { Sale: sale });
  const back = () => shop.run(till.returnGoods, { sale, lines: [{ line: line.id, qty: 1 }], reason: 'Broken', approvedBy: shop.staff.Supervisor, refunds: [shop.pay('Cash', 1120)] });
  await back();
  await refuses(shop.send([step(sale, 'MarkReturned')]), /not all of this sale was brought back/i);
  await back();
  assert.equal((await shop.entry(sale)).state, 'Returned');
});

test('The money of a finished sale is voided only together with the sale', async () => {
  const shop = await shopWith();
  const { id: sale } = await shop.sell([shop.line('fan', 1)]);
  const [paid] = await shop.rows('payment', { Sale: sale });
  shop.as('supervisor');
  await refuses(shop.send([step(paid.id, 'Void', { VoidReason: 'By hand', Key: paid.id })], [sale]), /Void the whole sale/);
  await shop.run(till.voidSale, { sale, reason: 'Wrong item' });
  assert.equal((await shop.entry(paid.id)).state, 'Voided');
});

test('Money collected on an account by mistake is still voided alone', async () => {
  const shop = await shopWith();
  const customer = await shop.buyer(5000);
  const { id: sale } = await shop.sell([shop.line('fan', 1)], { customer, payments: [shop.pay('OnCredit')] });
  const { id: paid } = await shop.run(till.collect, { customer, method: shop.methods.Cash, amount: 100 });
  shop.as('supervisor');
  await shop.send([step(paid, 'Void', { VoidReason: 'Counted twice', Key: paid })], [sale]);
  assert.equal((await owedOnAccount(shop.store, customer)).owed.toNumber(), 1120);
});

test('Cash given back that the drawer does not hold is saved with a warning', async () => {
  const shop = await shopWith({ openingCash: 100 });
  const card = shop.pay('Card', undefined, { reference: 'A1' });
  const { id: sale } = await shop.sell([shop.line('fan', 2)], { payments: [card] });
  const [line] = await shop.rows('saleLine', { Sale: sale });
  const back = (refund) => shop.run(till.returnGoods, { sale, lines: [{ line: line.id, qty: 1 }], reason: 'Broken', approvedBy: shop.staff.Supervisor, refunds: [refund] });
  assert.deepEqual((await back(shop.pay('Card', 1120, { reference: 'A2' }))).warnings, []);
  assert.match((await back(shop.pay('Cash', 1120))).warnings.join(), /PHP 1,020\.00 more cash went out of this drawer/);

  const { id: layaway } = await shop.run(till.startLayaway, { lines: [shop.line('fan', 1)], customer: await shop.buyer(), deposit: shop.pay('Card', 50, { reference: 'A3' }) });
  const gone = await shop.run(till.cancelLayaway, { sale: layaway, reason: 'Changed their mind', approvedBy: shop.staff.Supervisor, refunds: [shop.pay('Cash', 50)] });
  assert.match(gone.warnings.join(), /PHP 1,070\.00 more cash went out/);
});

test('A cashier writes no day into the books', async () => {
  const shop = await shopWith();
  shop.store.user = PEOPLE.cashier;
  const day = (Origin) => ({ op: 'create', contentType: 'journal', id: id(), data: {
    Key: `${Origin}:${shop.day}:1`, SourceId: `${Origin}:${shop.day}`, Origin, BusinessDate: shop.day, Period: shop.day.slice(0, 7), Description: 'By hand',
    Lines: [{ Account: '1010', Debit: 100, Credit: 0 }, { Account: '4110', Debit: 0, Credit: 100 }],
  } });
  for (const origin of ['Till', 'Stock', 'Manual']) await assert.rejects(shop.store.batch([day(origin)], { key: id() }), { status: 403 });
});

test('A deposit of a stay that was used on the bill is not voided', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 1 });
  const { payment: deposit } = await hotel.do('takeDeposit', { booking, method: hotel.ids.Cash, amount: 500 });
  const voided = (payment) => hotel.store.batch(inTurn({ id }, { bills: [booking], shifts: [hotel.ctx.shift] }, [step(payment, 'Void', { VoidReason: 'By hand', Key: payment })]), { key: id() });
  const { payment: used } = await hotel.do('takePayment', { booking, method: hotel.ids.FromDeposit, amount: 300 });
  await refuses(voided(deposit), /already used or returned/);
  await voided(used);
  await voided(deposit);
  assert.equal((await hotel.store.get(deposit)).state, 'Voided');
});

test('A sale made by hand under another key is not finished, so its goods never leave unpaid', async () => {
  const shop = await shopWith({ goods: { ride: { price: 100, service: true } } });
  const { id: real } = await shop.sell([shop.line('ride', 1)]);
  const [paid] = await shop.rows('saleLine', { Sale: real });
  const { Number: number, Key: key, ...head } = (await shop.entry(real));
  const wanted = ['Kind', 'Shift', 'Cashier', 'Location', 'BusinessDate', 'OpenedAt'];
  const facts = Object.fromEntries(wanted.map((name) => [name, head[name]]));
  const made = id();
  const lineFacts = Object.fromEntries(['LineNo', 'Item', 'Description', 'Unit', 'Factor', 'BusinessDate', 'VatClass', 'TaxSetting', 'Qty', 'ListPrice', 'UnitPrice', 'PriceIncludesVat', 'VatRate', 'DiscountKind', 'UnitCost', 'Category'].map((name) => [name, paid[name]]).filter(([, value]) => value !== undefined && value !== null));
  const finish = (Key) => shop.send([
    { op: 'create', contentType: 'sale', id: made, data: { ...facts, Key } },
    { op: 'create', contentType: 'saleLine', id: id(), data: { ...lineFacts, Sale: made } },
    step(made, 'Complete', { Total: 0, CompletedAt: shop.clock.now.toISOString(), Tenders: 0, Shift: shop.shift, Cashier: head.Cashier, BusinessDate: shop.day }),
  ]);
  await refuses(finish(made), /add up to|Total/);
  await refuses(finish(id()), /under its own id/);
});

test('Goods of a layaway that was ended by hand, without letting them go, are sold and put aside again', async () => {
  const shop = await shopWith();
  const aside = async (qty) => (await shop.run(till.startLayaway, { lines: [shop.line('fan', qty)], customer: await shop.buyer() })).id;
  const held = async () => (await shop.rows('reservation')).filter((row) => row.state === 'Held').map((row) => row.Qty);
  await shop.send([step(await aside(10), 'Cancel', { EndReason: 'By hand' })]);
  assert.deepEqual(await held(), [10]);
  await shop.sell([shop.line('fan', 1)]);
  assert.deepEqual(await held(), []);

  await shop.send([step(await aside(9), 'Cancel', { EndReason: 'By hand' })]);
  await aside(4);
  assert.deepEqual(await held(), [4]);
  await refuses(shop.sell([shop.line('fan', 6)]), /put aside/);
  await shop.sell([shop.line('fan', 5)]);
});
