// What the stock refuses somebody who does not use the screens but sends requests by hand, each with their own role. The requests go to a store in
// memory, and to a running barakoCMS when an empty one is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_PASSWORD=<of admin> node --test tests/inventory-access.test.mjs
// The server needs the settings in package/dist/self-transitions.example.txt. The test installs the shop and makes the staff; it can run again.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { submit } from '../web/demo/shop.mjs';
import { levelId } from '../web/parts/inventory/commands/common.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { adjustments, openSuggestions, stockCard, stockOnHand } from '../web/parts/inventory/reports.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { saveTaxRates } from '../web/parts/shared/tax-rates.mjs';
import { setUpBusiness } from '../tools/setup-business.mjs';
import { openShop, packageDocument } from './pos-helper.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const STAFF_PASSWORD = `${SUITE_PASSWORD}-staff`; // The same each time, because the test can run again on one server.
const NAMES = { owner: ['Olga Sy', 'Owner'], supervisor: ['Sergio Tan', 'Supervisor'], cashier: ['Carla Uy', 'Cashier'], clerk: ['Klaro Go', 'Stock clerk'], bookkeeper: ['Berta Lee', 'Bookkeeper'] };
const signInOf = (who) => NAMES[who][0].split(' ')[0].toLowerCase();
const id = () => crypto.randomUUID();
const make = (contentType, data, own = id()) => ({ op: 'create', contentType, id: own, data });
const move = (entry, transition, data = {}) => ({ op: 'transition', id: entry, transition, data });

async function inMemory() {
  const shop = await openShop({ goods: {}, belowZero: 'Warn' });
  const day = shop.day;
  const as = (who) => {
    shop.as(who);
    shop.store.user = shop.user;
    return shop.store;
  };
  const ctx = (who) => ({ now: shop.clock.now, businessDate: day, user: shop.as(who).user, shift: shop.shift, id });
  return { day, place: shop.place, as, ctx, cash: shop.methods.Cash };
}

async function onServer() {
  const day = new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10);
  const staff = ['Name,Position,SignIn', ...Object.entries(NAMES).map(([who, line]) => [...line, signInOf(who)].join(','))].join('\n');
  await setUpBusiness({
    server: SUITE_SERVER, kind: 'shop', admin: SUITE_USER, password: SUITE_PASSWORD, vat: true, from: '2025-01-01', business: { Name: 'Example Shop' }, staff: `${staff}\n`, passwords: () => ({ for: () => STAFF_PASSWORD }),
  }, (what, text) => assert.notEqual(what, 'differs', text));
  const stores = {};
  for (const who of Object.keys(NAMES)) {
    stores[who] = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: packageDocument('shop') });
    await stores[who].login(`${signInOf(who)}@staff.invalid`, STAFF_PASSWORD);
  }
  const cashier = (await stores.owner.list('staff')).find((entry) => entry.data.Name === NAMES.cashier[0]).id;
  const ctx = (who) => ({ now: new Date(), businessDate: day, user: stores[who].user, shift: ctx.shift, id });
  ctx.shift = (await submit(stores.cashier, till.openShift, { drawer: `Test ${id().slice(0, 8)}`, cashier, openingCash: 0, businessDate: day }, ctx('cashier'))).id;
  const cash = (await stores.owner.list('payMethod')).find((entry) => entry.data.Kind === 'Cash').id;
  return { day, place: (await stores.owner.list('location'))[0].id, as: (who) => stores[who], ctx, cash };
}

let ready;
/** An item with 20 on hand that cost 6 each, and requests by hand on it. */
async function start() {
  const shop = await (ready ??= SUITE_SERVER ? onServer() : inMemory());
  const run = (who, command, input) => submit(shop.as(who), command, input, shop.ctx(who));
  const item = (await run('owner', stock.addItem, { code: `T-${id()}`, name: 'Soap', unit: 'piece', price: 10, cost: 6, opening: { qty: 20 } })).id;
  const level = levelId(item, shop.place);
  const send = async (who, ...steps) => shop.as(who).batch(steps);
  const line = (data, own) => make('stockMove', { Kind: 'Adjust', Reason: 'Lost', Item: item, Location: shop.place, BusinessDate: shop.day, At: new Date().toISOString(), Level: level, ...data }, own);
  const seen = async (entry) => { const { data, state } = await shop.as('owner').get(entry); return { ...data, state }; };
  const onHand = async () => { const { Balance, Value, AverageCost, state } = await seen(level); return [Balance, Value, AverageCost, state]; };
  return { ...shop, run, item, level, send, line, seen, onHand };
}

const UNTOLD = /line/i;
const refused = async (work, statuses, words = /./) => assert.rejects(work, (error) => {
  assert.ok(statuses.includes(error.status), `answered ${error.status} ${error.message}`);
  assert.match(error.message, words);
  return true;
});

test('Nobody changes stock without the line that tells why, and what was started without one is undone by the next movement', async () => {
  const { run, item, level, send, line, onHand, cash } = await start();
  for (const who of ['cashier', 'clerk', 'owner']) {
    await refused(send(who, move(level, 'Issue', { MoveQty: 5 }), move(level, 'Settle')), [400, 422], UNTOLD);
    await refused(send(who, move(level, 'Issue', { MoveQty: 5 }), move(level, 'Settle', { Line: id() })), [422], /Every movement of stock has a line/);
  }
  const own = id();
  await send('clerk', move(level, 'Issue', { MoveQty: 5 }), line({ StockQty: -5 }, own), move(level, 'Settle', { Line: own }));
  assert.deepEqual(await onHand(), [15, 90, 6, 'Ready']);
  await refused(send('clerk', move(level, 'Issue', { MoveQty: 5 }), move(level, 'Settle', { Line: own })), [422], /Every movement of stock has a line/);

  await send('cashier', move(level, 'Issue', { MoveQty: 5 }));
  await run('cashier', till.sell, { lines: [{ item, qty: 1 }], payments: [{ method: cash }] });
  assert.deepEqual(await onHand(), [14, 84, 6, 'Ready']);
});

test('A movement nobody finished changes no figure on the screens, and a count or an adjustment that agrees with the shelf clears it', async () => {
  for (const [started, data] of [['Issue', { MoveQty: 5 }], ['Receive', { MoveQty: 5, GivenValue: 100 }]]) {
    const { as, run, item, level, place, send, onHand } = await start();
    const shown = async () => { const [row] = (await stockOnHand(as('owner'), { location: place })).rows.filter((each) => each.item === item); return [row.qty, row.value]; };
    await send('clerk', move(level, started, data));
    assert.equal((await onHand())[3], 'Moving');
    assert.deepEqual(await shown(), [20, 120]);
    const { id: count } = await run('clerk', stock.recordCount, { location: place, lines: [{ item, counted: 20 }] });
    await run('owner', stock.postCount, { count });
    assert.deepEqual([await onHand(), await shown()], [[20, 120, 6, 'Ready'], [20, 120]]);

    await send('clerk', move(level, started, data));
    await run('owner', stock.adjustStock, { reason: 'Correction', lines: [{ item, newQty: 20 }] });
    assert.deepEqual(await onHand(), [20, 120, 6, 'Ready']);
  }
});

test('A movement with its line is settled and not undone, and it has one line only', async () => {
  const { run, item, level, send, line, onHand } = await start();
  const own = id();
  await refused(send('clerk', move(level, 'Issue', { MoveQty: 5 }), line({ StockQty: -5 }), line({ StockQty: -5 }, own), move(level, 'Settle', { Line: own })), [409, 422]);
  await send('clerk', move(level, 'Issue', { MoveQty: 5 }), line({ StockQty: -5 }, own));
  await refused(send('clerk', move(level, 'Undo')), [422], /finished and not undone/);
  await run('clerk', stock.adjustStock, { reason: 'Lost', lines: [{ item, qty: -1 }] });
  assert.deepEqual(await onHand(), [14, 84, 6, 'Ready']);
});

test('A cashier brings no stock in: there is no return, and a stock movement is not hers to write', async () => {
  const { level, send, line, onHand } = await start();
  const own = id();
  await refused(send('cashier', move(level, 'Receive', { MoveQty: 5, GivenValue: 30 }), move(level, 'Settle')), [400, 422], UNTOLD);
  await refused(send('cashier', move(level, 'Receive', { MoveQty: 5, GivenValue: 30 }), line({ StockQty: 5 }, own), move(level, 'Settle', { Line: own })), [403]);
  assert.deepEqual(await onHand(), [20, 120, 6, 'Ready']);
});

test('Goods come in at no cost only when they are marked as free, and the mark is not left for the next ones', async () => {
  const { run, item, level, send, line, onHand } = await start();
  const receive = (own, more) => [move(level, 'Receive', { MoveQty: 5, GivenValue: 0, ...more }), line({ StockQty: 5, Reason: 'Found' }, own), move(level, 'Settle', { Line: own })];
  await refused(send('clerk', ...receive(id())), [422], /mark them as free goods/);
  await send('clerk', ...receive(id(), { FreeGoods: true }));
  await refused(send('clerk', ...receive(id())), [422], /mark them as free goods/);
  assert.deepEqual(await onHand(), [25, 120, 4.8, 'Ready']);

  const { id: supplier } = await run('clerk', stock.addSupplier, { name: `Supplier ${id()}` });
  const deliver = (more) => run('clerk', stock.receiveDelivery, { supplier, lines: [{ item, qty: 5, unitCost: 0, ...more }] });
  await assert.rejects(deliver(), /Write what Soap cost, or mark it as free goods/);
  await deliver({ free: true });
  assert.deepEqual(await onHand(), [30, 120, 4, 'Ready']);
});

test('A delivery puts into stock the quantity and the cost that are on its line', async () => {
  const { run, item, level, place, day, send, onHand } = await start();
  const { id: supplier } = await run('clerk', stock.addSupplier, { name: `Supplier ${id()}` });
  const receipt = id();
  await send('owner', make('itemUnit', { Item: item, Name: 'box', Factor: 2 }));
  await send('clerk', make('receipt', { Kind: 'Receipt', Supplier: supplier, Location: place, BusinessDate: day }, receipt));
  const deliver = (moved, value, own = id()) => send('clerk', move(level, 'Receive', { MoveQty: moved, GivenValue: value }), make('receiptLine', {
    Receipt: receipt, Supplier: supplier, Item: item, Location: place, BusinessDate: day, Unit: 'box', Factor: 2, Qty: 5, UnitCost: 12, PriceIncludesVat: true, VatRate: 0, Level: level, StockQty: moved,
  }, own), move(level, 'Settle', { Line: own }));
  await refused(deliver(5, 60), [422], /must take all of it into the stock/);
  await refused(deliver(10, 30), [422], /takes the cost that is on the line/);
  await deliver(10, 60);
  assert.deepEqual(await onHand(), [30, 180, 6, 'Ready']);
});

test('A delivery claims only the VAT rate of its own day, from a supplier who charges VAT, and a return gives back the rate it came with', async () => {
  const { as, run, day, place, send, seen } = await start();
  const { id: item } = await run('owner', stock.addItem, { code: `T-${id()}`, name: 'Repair', unit: 'piece', price: 10, cost: 6, trackStock: false });
  const settings = async () => (await as('owner').list('taxSetting')).sort((a, b) => (a.data.EffectiveFrom < b.data.EffectiveFrom ? 1 : -1));
  const before = '2024-01-01';
  if (!(await settings()).some((entry) => entry.data.EffectiveFrom === before)) {
    const { ReplacedOn, Ended, ...data } = (await settings())[0].data;
    await saveTaxRates(as('owner'), { data: { ...data, EffectiveFrom: before, VatRegistered: false } });
  }
  const [now, unregistered] = [(await settings())[0].id, (await settings()).find((entry) => entry.data.EffectiveFrom === before).id];
  const [charges, chargesNone] = [(await run('owner', stock.addSupplier, { name: `V ${id()}`, chargesVat: true })).id, (await run('owner', stock.addSupplier, { name: `N ${id()}` })).id];
  const paper = async ({ Supplier = charges, BusinessDate = day, Kind = 'Receipt', Dated = BusinessDate, ...data }) => {
    const [receipt, line] = [id(), id()];
    const common = { Supplier, Location: place, BusinessDate };
    await send('clerk', make('receipt', { Kind, ...common, BusinessDate: Dated }, receipt), make('receiptLine', { Receipt: receipt, ...common, Item: item, Unit: 'piece', Factor: 1, Qty: 10, UnitCost: 112, PriceIncludesVat: true, ...data }, line));
    return line;
  };
  await refused(paper({ VatRate: 0.12 }), [422], /^This page is older than the server.*open it again/);
  await refused(paper({ VatRate: 0.5, TaxSetting: now }), [422], /not the one in force/);
  await refused(paper({ VatRate: 0.01, TaxSetting: now }), [422], /not the one in force/);
  await refused(paper({ VatRate: 0.12, TaxSetting: now, Supplier: chargesNone }), [422], /does not charge VAT/);
  for (const TaxSetting of [now, unregistered]) await refused(paper({ VatRate: 0.12, TaxSetting, BusinessDate: '2024-06-01' }), [422], /not registered for VAT on 2024-06-01/);
  await refused(paper({ VatRate: 0.12, TaxSetting: now, Dated: '2024-06-01' }), [422], /date of its delivery/);

  await paper({ VatRate: 0, Supplier: chargesNone });
  await paper({ VatRate: 0, BusinessDate: '2024-06-01' });
  const line = await paper({ VatRate: 0.12, TaxSetting: now });
  assert.equal((await seen(line)).InputVat, 120);
  const back = { Kind: 'Return', ReturnOf: line, Qty: -1 };
  for (const VatRate of [0, 0.5]) await refused(paper({ ...back, VatRate, TaxSetting: now }), [422], /VAT it came with/);
  await refused(paper({ ...back, VatRate: 0.12, PriceIncludesVat: false }), [422], /VAT it came with/);
  assert.equal((await seen(await paper({ ...back, VatRate: 0.12 }))).InputVat, -12);
});

test('Only the owner or a supervisor sets a price, and a stock clerk suggests one', async () => {
  const { run, item, seen, send, as } = await start();
  const before = await seen(item);
  const { state, ...data } = before;
  for (const who of ['clerk', 'cashier']) await refused(as(who).update(item, { ...data, Price: 1 }), [403]);
  const goods = (more) => make('item', { Code: `T-${id()}`, Name: 'Mug', Kind: 'Goods', Unit: 'piece', Cost: 40, TrackStock: true, ...more });
  await refused(send('clerk', goods({ Price: 1 })), [403]);
  await refused(run('clerk', stock.setPrice, { item, markup: 50 }), [403]);
  assert.equal((await seen(item)).Price, 10);

  const { id: suggested, price } = await run('clerk', stock.suggestPrice, { item, markup: 100, reason: 'Others sell it for more' });
  assert.equal(price, 12);
  await refused(send('clerk', move(suggested, 'Accept')), [403]);
  const { update } = await run('supervisor', stock.setPrice, { suggestion: suggested });
  await as('supervisor').update(update.id, update.data);
  assert.deepEqual([(await seen(item)).Price, (await seen(suggested)).state], [12, 'Accepted']);
  await assert.rejects(run('owner', stock.setPrice, { suggestion: suggested }), /already answered/);

  const mug = (await run('clerk', stock.addItem, { code: `T-${id()}`, name: 'Mug', unit: 'piece', cost: 40, price: 60 })).id;
  assert.equal((await seen(mug)).Price ?? null, null);
  const { rows } = await openSuggestions(as('owner'), { item: mug });
  assert.deepEqual(rows.map((row) => [row.name, row.price, row.markup]), [['Mug', 60, 50]]);
  await run('owner', stock.declinePrice, { suggestion: rows[0].id, reason: 'Wait for the next delivery' });
  assert.equal((await openSuggestions(as('owner'), { item: mug })).rows.length, 0);
});

test('A payment to a supplier is voided by the owner or a supervisor, their own too, and by nobody else or later', async () => {
  const { as, ctx, run, send, seen, day, cash } = await start();
  const { id: supplier } = await run('owner', stock.addSupplier, { name: `Supplier ${id()}` });
  const pay = async (who, more = {}, on = {}) => (await submit(as(who), stock.paySupplier, { supplier, method: cash, amount: 100, advance: true, ...more }, { ...ctx(who), ...on })).id;
  const undo = (who, payment, data = { VoidReason: 'Wrong supplier' }) => send(who, move(payment, 'Void', data));
  const byBookkeeper = await pay('bookkeeper');
  for (const who of ['bookkeeper', 'clerk', 'cashier']) for (const payment of [byBookkeeper, await pay('owner')]) await refused(undo(who, payment), [403]);

  await refused(undo('owner', byBookkeeper, {}), [400]);
  await undo('owner', byBookkeeper);
  for (const who of ['owner', 'supervisor']) {
    const own = await pay(who);
    await undo(who, own);
    const { state, VoidReason, Amount } = await seen(own);
    assert.deepEqual([state, VoidReason, Amount], ['Voided', 'Wrong supplier', 100]);
    if (SUITE_SERVER) assert.equal(await whoVoided(as(who), own), as(who).user.id);
  }

  const drawerDated = async (date) => {
    const { steps } = await stock.paySupplier(as('owner'), { supplier, method: cash, amount: 100, advance: true, fromDrawer: true }, ctx('owner'));
    steps.find((step) => step.contentType === 'supplierPayment').data.BusinessDate = date;
    return steps;
  };
  for (const date of [addDays(day, -1), addDays(day, 1)]) await refused(send('owner', ...await drawerDated(date)), [422], /belongs to the day of its shift/);
  await send('owner', ...await drawerDated(day));

  const [fromDrawer, today] = [await pay('owner', { fromDrawer: true }), await pay('owner')];
  const earlier = await pay('owner', {}, { businessDate: addDays(day, -30) });
  await refused(undo('owner', earlier), [422], /That day is finished/);
  await run('cashier', till.closeShift, { counted: { cash: 0 }, note: 'Test' });
  await refused(undo('owner', fromDrawer), [422], /The shift that paid this is closed/);
  await undo('owner', today);
});

const onlyServer = { skip: !SUITE_SERVER && 'needs SUITE_SERVER' };

test('A stock movement sent as hidden is seen by the clerk and the owner, in the history and the adjustments, and counts', onlyServer, async () => {
  const { as, day, item, level, line, onHand, place, send } = await start();
  const own = id();
  await send('clerk', move(level, 'Issue', { MoveQty: 5 }), { ...line({ StockQty: -5 }, own), sensitivity: 'Hidden' }, move(level, 'Settle', { Line: own }));
  assert.deepEqual(await onHand(), [15, 90, 6, 'Ready']);
  for (const who of ['clerk', 'owner']) {
    const store = as(who);
    assert.equal((await store.get(own)).data.StockQty, -5, who);
    const { rows } = await adjustments(store, { from: day, to: day });
    assert.deepEqual(rows.filter((row) => row.id === own).map((row) => [row.kind, row.qty, row.alone]), [['Adjust', -5, false]], who);
    const card = await stockCard(store, { item, location: place, from: day, to: day });
    assert.deepEqual(card.rows.map((row) => row.in - row.out).sort(), [-5, 20], who);
  }
});

test('A stock clerk still gets neither the birth date nor the ID of a customer, nor a type the role may not read', onlyServer, async () => {
  const { as, send } = await start();
  const customer = make('customer', { LastName: 'Closed', BirthDate: '1990-01-01', IdNumber: 'X-2' });
  await send('owner', customer);
  assert.equal((await as('owner').get(customer.id)).data.IdNumber, 'X-2');
  const read = async (type, entry) => {
    const answer = await fetch(`${SUITE_SERVER}/api/contents${entry ? `/${entry}` : `?contentType=${type}`}`, { headers: { authorization: `Bearer ${as('clerk').session.token}` } });
    return { status: answer.status, text: await answer.text() };
  };
  for (const type of ['customer', 'shift', 'payment', 'journal']) assert.doesNotMatch((await read(type)).text, /X-2|1990-01-01|"contentType":"(shift|payment|journal)"/i, type);
  const { text } = await read('customer', customer.id);
  assert.doesNotMatch(text, /X-2|1990-01-01/);
  const shift = (await as('owner').list('shift'))[0].id;
  const denied = await read('shift', shift);
  assert.ok([403, 404].includes(denied.status), `answered ${denied.status}`);
});

async function whoVoided(store, payment) {
  const answer = await fetch(`${SUITE_SERVER}/api/contents/${payment}/history`, { headers: { authorization: `Bearer ${store.session.token}` } });
  const changes = (await answer.json()).items.filter((change) => change.data?.VoidReason === 'Wrong supplier');
  assert.equal(changes.length, 1);
  return changes[0].lastModifiedBy;
}
