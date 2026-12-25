// What a refused entry says: with it a person has to be able to type the entry again.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { LocalStore, MemoryPersistence } from '../web/engine/local-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { entryWords, isTyped } from '../web/shell/entry-words.mjs';
import { behindOf, takenOut } from '../web/shell/connect-server.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';
import { packageDocument, selfTransitions } from './pos-helper.mjs';

const DAY = '2026-07-06';
const suite = packageDocument('full');
const id = () => crypto.randomUUID();
const now = () => new Date(`${DAY}T03:00:00Z`);
const owner = { id: id(), name: 'olga', roles: ['Owner'] };
const ctx = (user) => ({ now: now(), businessDate: DAY, user, id });

/** A value of its own for each field, and the words it has to be found by. */
function sampleOf(field, at) {
  const number = 1000 + at;
  if (field.type === 'reference') return [field.id, `Name ${field.id.slice(0, 8)}`];
  if (field.type === 'money') return [number + 0.25, `${number.toLocaleString('en-US')}.25`];
  if (field.type === 'decimal') return field.name.endsWith('Rate') ? [at / 1000, `${at / 10}%`] : [number + 0.125, `${number.toLocaleString('en-US')}.125`];
  if (field.type === 'int') return [number, number.toLocaleString('en-US')];
  if (field.type === 'bool') return [false, `${field.displayName.slice(1)} no`];
  if (field.type === 'choice') return [field.options.at(-1).value, field.options.at(-1).label];
  if (field.type === 'datetime') return [`2026-07-06T03:${String(at % 60).padStart(2, '0')}:00Z`, `11:${String(at % 60).padStart(2, '0')}`];
  if (field.type === 'json') return [[{ Account: `code${at}`, Debit: number }], `code${at}`];
  return [`typed text ${at}`, `typed text ${at}`];
}

test('Every field a person types is told, for every kind of entry', async () => {
  let fields = 0;
  const store = { definition: (name) => suite.contentTypes[name], get: async (one) => ({ type: 'item', data: { Name: `Name ${one.slice(0, 8)}` } }) };
  for (const [contentType, type] of Object.entries(suite.contentTypes)) {
    const typed = type.fields.filter((field) => isTyped(contentType, field));
    const samples = typed.map((field, at) => sampleOf({ ...field, id: id() }, at + 1));
    const data = Object.fromEntries(typed.map((field, at) => [field.name, samples[at][0]]));
    const text = (await entryWords(store, [{ op: 'create', contentType, id: id(), data }])).join('\n');
    typed.forEach((field, at) => assert.ok(text.includes(samples[at][1]), `${contentType}.${field.name}: ${samples[at][1]} in ${text}`));
    fields += typed.length;
  }
  assert.ok(fields > 300, `${fields} fields`);
});

test('What is left out as worked out by the suite holds nothing that a screen asks for', () => {
  const left = Object.entries(suite.contentTypes).flatMap(([name, type]) => type.fields.filter((field) => !field.computed && !isTyped(name, field)).map((field) => `${name}.${field.name}`));
  assert.ok(left.length > 100, `${left.length} fields`);
  const ASKED = ['Qty', 'UnitCost', 'UnitPrice', 'Amount', 'AmountOff', 'PercentOff', 'Supplier', 'SupplierInvoice', 'Customer', 'BusinessDate', 'DueDate', 'Note', 'Notes', 'Reason', 'Reference', 'Item', 'Unit', 'Lines', 'DiscountIds'];
  const own = ['stockLevel', 'reservation', 'turn', 'roomUse', 'auditNote', 'basicGoodsUse'];
  assert.deepEqual(left.filter((one) => ASKED.includes(one.split('.')[1]) && !own.includes(one.split('.')[0])), []);
});

async function shop() {
  const server = new FakeServer(suite, { users: [owner], selfTransitions, timeZone: 'Asia/Manila', clock: now });
  await setUpShop(server.store, { day: DAY, id, vat: true, belowZero: 'Refuse' });
  server.store.user = owner;
  const run = (command, input, store = server.store) => submit(store, command, input, ctx(owner));
  const supplier = (await run(stock.addSupplier, { name: 'Wholesaler', chargesVat: true })).id;
  const items = [];
  for (let i = 1; i <= 9; i++) items.push((await run(stock.addItem, { code: `S${i}`, name: `Soap ${i}`, unit: 'piece', price: 100, cost: 40, vat: 'Vatable' })).id);
  await run(stock.receiveDelivery, { supplier, supplierInvoice: 'DR-1', lines: items.map((item) => ({ item, qty: 5, unitCost: 40 })) });
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument: suite, fetch: server.fetch });
  await api.login(owner.name, 'x');
  const store = new OfflineStore(api, { packageDocument: suite, persistence: new MemoryPersistence(), selfTransitions, timeZone: 'Asia/Manila', schedule: () => 0, clock: now });
  await store.belongTo(owner.id);
  for (const type of Object.keys(suite.contentTypes)) if (store.can('read', type)) await store.list(type, { limit: 1000 });
  return { server, store, supplier, items, run, here: (command, input) => run(command, input, store) };
}

test('A refused delivery tells each of its lines with cost and discount, and its supplier, number, dates and note', async () => {
  const { server, store, supplier, items, run, here } = await shop();
  server.down = true;
  await store.list('item');
  await here(stock.receiveDelivery, { supplier, supplierInvoice: 'DR-2', includesVat: false, termsDays: 30, note: 'Two bags wet', lines: items.map((item, i) => ({ item, qty: i + 1, unitCost: 10.0125, amountOff: i === 8 ? 1.25 : undefined })) });
  server.down = false;
  // Somebody types the same paper on another device first.
  await run(stock.receiveDelivery, { supplier, supplierInvoice: 'DR-2', lines: [{ item: items[0], qty: 1, unitCost: 1 }] });
  await store.sync();
  const [refused, ...others] = store.queue();
  assert.deepEqual([refused.status, others.length], ['conflict', 0]);
  const [paper, ...lines] = await entryWords(store, refused.steps);
  assert.equal(paper, 'Delivery received or returned: kind Goods received, supplier Wholesaler, location Store, business date Mon 6 Jul 2026, due date Wed 5 Aug 2026, supplier invoice or delivery number DR-2, note Two bags wet');
  assert.equal(lines.length, 9);
  assert.equal(lines[0], 'Line of a delivery: item Soap 1, unit piece, qty 1, unit cost 10.0125, cost includes VAT no, VAT rate 12%');
  assert.equal(lines[8], 'Line of a delivery: item Soap 9, unit piece, qty 9, unit cost 10.0125, discount, amount 1.25, cost includes VAT no, VAT rate 12%');
});

test('Goods written off or counted tell the item and how many', async () => {
  const { run, server: { store }, items } = await shop();
  const made = [];
  const kept = { __proto__: LocalStore.prototype, list: (...a) => store.list(...a), get: (...a) => store.get(...a), can: () => true, definition: (name) => store.definition(name), preview: (...a) => store.preview(...a), batch: async (steps) => { made.push(steps); return { steps: [] }; } };
  await run(stock.adjustStock, { reason: 'Damaged', note: 'Fell', lines: [{ item: items[0], qty: -2 }] }, kept);
  assert.equal(made.length, 1);
  assert.match((await entryWords(store, made[0])).join('\n'), /item Soap 1, .*issue 2\b/);
});

test('ID numbers are left out where they are not kept', async () => {
  const store = { definition: (name) => suite.contentTypes[name], get: async () => null };
  const steps = [{ op: 'create', contentType: 'customer', id: id(), data: { LastName: 'Cruz', FirstName: 'Ana', IdNumber: 'N-123' } }];
  assert.match((await entryWords(store, steps))[0], /N-123/);
  assert.deepEqual(await entryWords(store, steps, { leaveOut: ['customer.IdNumber'] }), ['Guest or customer: last name Cruz, first name Ana']);
});

test('Before an entry is taken out, the ones behind it are named with what becomes of each', async () => {
  const { server, store, supplier, items, run, here } = await shop();
  server.down = true;
  await store.list('item');
  const newOne = id();
  await store.batch([{ op: 'create', contentType: 'supplier', id: newOne, data: { Name: 'New trader', ChargesVat: false, TermsDays: 0 } }, ...(await stock.addItem(store, { code: 'NEW', name: 'New soap', unit: 'piece', price: 1, cost: 1 }, ctx(owner))).steps]);
  await here(stock.receiveDelivery, { supplier: newOne, supplierInvoice: 'N-1', lines: [{ item: items[0], qty: 1, unitCost: 10 }] });
  await here(stock.receiveDelivery, { supplier, supplierInvoice: 'N-2', lines: [{ item: items[0], qty: 1, unitCost: 10 }] });
  await here(stock.receiveDelivery, { supplier, supplierInvoice: 'N-3', lines: [{ item: items[1], qty: 1, unitCost: 10 }] });
  const [trader, bill, sameGoods, other] = store.queue();
  assert.deepEqual(behindOf(store.queue(), trader.key).map(({ key, becomes }) => [key, becomes]), [[bill.key, 'refused'], [sameGoods.key, 'waits']]);
  assert.deepEqual(behindOf(store.queue(), bill.key).map(({ key, becomes }) => [key, becomes]), [[sameGoods.key, 'sent']]);
  assert.deepEqual(behindOf(store.queue(), other.key), []);

  // As it is said, so it happens.
  await run(stock.addItem, { code: 'NEW', name: 'Other soap', unit: 'piece', price: 1, cost: 1 });
  server.down = false;
  await store.sync();
  assert.deepEqual(store.queue().map((item) => item.status), ['conflict', 'blocked', 'blocked']);
  await store.discard(trader.key, 'Wrong name');
  await store.sync();
  assert.deepEqual(store.queue().map(({ key, status }) => [key, status]), [[bill.key, 'conflict'], [sameGoods.key, 'blocked']]);
  await store.discard(bill.key, 'Typed again');
  await store.sync();
  assert.deepEqual(store.queue(), []);
  assert.deepEqual((await server.store.list('receipt')).map((entry) => entry.data.SupplierInvoice).sort(), ['DR-1', 'N-2', 'N-3']);

  const out = await takenOut(store);
  assert.deepEqual(out.map((one) => one.note), ['Typed again', 'Wrong name']);
  assert.match(out[0].lines.join('\n'), /N-1.*\n.*Soap 1.*unit cost 10\.00/);
});
