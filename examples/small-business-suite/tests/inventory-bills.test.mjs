// What a stock clerk who does not use the screens can write on the bill of a supplier, for a business that is registered for VAT and for one that is not.
// The requests go to a store in memory, and by hand to a running barakoCMS when an empty one is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_VAT=<yes or no> SUITE_PASSWORD=<of admin> node --test tests/inventory-bills.test.mjs
// The server needs the settings in package/dist/self-transitions.example.txt. The test installs the shop and makes the staff; it can run again.
import test from 'node:test';
import assert from 'node:assert/strict';
import { randomUUID as id } from 'node:crypto';
import { ApiStore } from '../web/engine/api-store.mjs';
import { submit } from '../web/demo/shop.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { supplierBills } from '../web/parts/inventory/payables.mjs';
import { setUpBusiness } from '../tools/setup-business.mjs';
import { openShop, packageDocument, refuses } from './pos-helper.mjs';

const { SUITE_SERVER, SUITE_VAT, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const STAFF = [['Olga Sy', 'Owner', 'olga'], ['Klaro Go', 'Stock clerk', 'klaro']];
const only = (vat) => ({ skip: SUITE_SERVER && SUITE_VAT !== vat ? `The server is not the one with SUITE_VAT=${vat}` : false });
const make = (contentType, data) => ({ op: 'create', contentType, id: id(), data });

async function inMemory(vat) {
  const shop = await openShop({ vat });
  const as = (who) => {
    shop.as(who);
    shop.store.user = shop.user;
    return shop.store;
  };
  const send = (steps) => as('clerk').batch(steps).then(() => ({ status: 200, why: '' }), (error) => ({ status: error.status, why: error.message }));
  return { as, send, day: shop.day, now: () => shop.clock.now };
}

async function call(method, path, body, token) {
  const response = await fetch(SUITE_SERVER + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: `Bearer ${token}` }) }, body: body && JSON.stringify(body) });
  const text = await response.text();
  return { status: response.status, body: text ? JSON.parse(text) : null };
}

async function onServer(vat) {
  const password = `${SUITE_PASSWORD}-staff`; // The same each time, because the test can run again on one server.
  await setUpBusiness({
    server: SUITE_SERVER, kind: 'shop', admin: SUITE_USER, password: SUITE_PASSWORD, vat, from: '2025-01-01', business: { Name: 'Example Shop' },
    staff: `Name,Position,SignIn\n${STAFF.map((row) => row.join(',')).join('\n')}\n`, passwords: () => ({ for: () => password }),
  }, (what, text) => assert.notEqual(what, 'differs', text));
  const open = async (name) => {
    const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: packageDocument('shop') });
    await store.login(`${name}@staff.invalid`, password);
    return store;
  };
  const stores = { owner: await open('olga'), clerk: await open('klaro') };
  const { token } = (await call('POST', '/api/auth/login', { username: 'klaro@staff.invalid', password })).body;
  const send = async (steps) => {
    const { status, body } = await call('POST', '/api/contents/batch', { steps }, token);
    return { status, why: (body?.errors ?? []).map((error) => error.reason).join(' ') || body?.detail || '' };
  };
  return { as: (who) => stores[who], send, day: new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10), now: () => new Date() };
}

const ready = {};
async function start(vat) {
  const shop = await (ready[vat] ??= SUITE_SERVER ? onServer(vat) : inMemory(vat));
  const owner = () => shop.as('owner');
  const run = (command, input) => submit(owner(), command, input, { now: shop.now(), businessDate: shop.day, user: owner().user, id });
  const [place, tax] = [(await owner().list('location'))[0].id, (await owner().list('taxSetting')).find((entry) => !entry.data.ReplacedOn)];
  assert.equal(tax.data.VatRegistered, vat);
  const supplier = async (chargesVat = true) => (await run(stock.addSupplier, { name: `S ${id()}`, chargesVat })).id;
  const goods = async (more) => (await run(stock.addItem, { code: `B-${id()}`, name: 'Soap', unit: 'piece', price: 112, cost: 56, ...more })).id;
  const [seller, item] = [await supplier(), await goods({ trackStock: false })];

  /** Ten pieces at 56.00 with VAT on top, unless the paper says otherwise. */
  const paper = async (line, head = {}) => {
    const common = { Supplier: seller, Location: place, BusinessDate: shop.day };
    const receipt = make('receipt', { Kind: line.ReturnOf ? 'Return' : 'Receipt', ...common, ...head });
    const row = make('receiptLine', { Receipt: receipt.id, ...common, Item: item, Unit: 'piece', Factor: 1, Qty: 10, UnitCost: 56, PriceIncludesVat: false, VatRate: 0, ...line });
    return { ...await shop.send([receipt, row]), receipt: receipt.id, line: row.id };
  };
  const refused = async (work, words, status = 422) => {
    const answer = await work;
    assert.equal(answer.status, status, `answered ${answer.status} ${answer.why}`);
    assert.match(answer.why, words);
    assert.equal(await owner().get(answer.receipt), null, 'nothing of a refused bill is kept');
  };
  const billed = async (work) => {
    const answer = await work;
    assert.equal(answer.status, 200, answer.why);
    const { data } = await owner().get(answer.line);
    return { ...answer, amounts: [data.LineTotal, data.InputVat, data.NetCost] };
  };
  const owed = async (from = seller) => (await supplierBills(owner(), { supplier: from })).rows.map((row) => row.total.toNumber());
  return { run, paper, refused, billed, owed, supplier, goods, seller, item, place, other: await supplier(false), tax: tax.id };
}

test('A bill with VAT on top is owed in full by a registered business, and leaving the VAT out is refused', only('yes'), async () => {
  const { paper, refused, billed, owed, other, tax, seller } = await start(true);
  await refused(paper({}), /VAT on top/);
  assert.deepEqual(await owed(), []);
  // 10 x 56.00 = 560.00, and 12% of it is 67.20. Together 627.20.
  assert.deepEqual((await billed(paper({ VatRate: 0.12, TaxSetting: tax }))).amounts, [627.2, 67.2, 560]);
  assert.deepEqual(await owed(), [627.2]);
  assert.deepEqual((await billed(paper({ Supplier: other }, { Supplier: other }))).amounts, [560, 0, 560]);
  await refused(paper({ Supplier: other }, { Supplier: seller }), /supplier of its delivery/);
});

test('A business that is not registered owes the VAT on top as well, as part of the cost, and claims none', only('no'), async () => {
  const { paper, refused, billed, owed, other, tax } = await start(false);
  await refused(paper({}), /VAT on top/);
  await refused(paper({ VatRate: 0.12, TaxSetting: tax }), /not registered for VAT/);
  assert.deepEqual(await owed(), []);
  // 56.00 and 6.72 VAT is 62.72 each, so ten are 627.20.
  assert.deepEqual((await billed(paper({ UnitCost: 62.72, PriceIncludesVat: true }))).amounts, [627.2, 0, 627.2]);
  assert.deepEqual(await owed(), [627.2]);
  assert.deepEqual((await billed(paper({ Supplier: other }, { Supplier: other }))).amounts, [560, 0, 560]);
});

for (const [name, vat, right] of [['registered', true, { VatRate: 0.12 }], ['unregistered', false, { UnitCost: 62.72, PriceIncludesVat: true }]]) {
  test(`The amount of a bill is worked out by the server and not taken from the request, for a business that is ${name}`, only(vat ? 'yes' : 'no'), async () => {
    const { paper, refused, billed, owed, tax } = await start(vat);
    const line = { ...right, ...(vat && { TaxSetting: tax }) };
    await refused(paper(line, { Total: 560 }), /sum of its lines/);
    await refused(paper({ ...line, AmountOff: -100 }), /discount/i);
    await refused(paper({ ...line, AmountOff: 700 }), /discount/i);
    for (const claimed of [{ LineTotal: 560 }, { LineTotal: 627.2 }, { InputVat: 500 }, { NetCost: 60 }]) await refused(paper({ ...line, ...claimed }), /computed by the server/, 400);
    assert.deepEqual(await owed(), []);
    assert.deepEqual((await billed(paper(line))).amounts, vat ? [627.2, 67.2, 560] : [627.2, 0, 627.2]);
    assert.deepEqual(await owed(), [627.2]);
  });

  test(`Goods go back for what they were billed, no more and no less, for a business that is ${name}`, only(vat ? 'yes' : 'no'), async () => {
    const { paper, refused, billed, goods, tax } = await start(vat);
    const { line } = await billed(paper({ ...right, ...(vat && { TaxSetting: tax }) }));
    const back = (more) => paper({ ReturnOf: line, Qty: -5, UnitCost: 62.72, PriceIncludesVat: true, VatRate: right.VatRate ?? 0, ...more });
    // 627.20 for ten, so 313.60 for five.
    await refused(back({ UnitCost: 1000 }), /313\.6/);
    await refused(back({ UnitCost: 56 }), /313\.6/);
    await refused(back({ AmountOff: 50 }), /313\.6/);
    await refused(back({ UnitCost: 0, AmountOff: 313.6 }), /313\.6/);
    await refused(back({ UnitCost: 62.73, AmountOff: -0.05 }), /313\.6/);
    await refused(back({ Item: await goods() }), /not what came/);
    await refused(paper({ ...right, ...(vat && { TaxSetting: tax }) }, { Kind: 'Return' }), /names the delivery line/);
    for (const half of [1, 2]) assert.equal((await billed(back({}))).amounts[0], -313.6, `half ${half}`);
    await refused(back({ Qty: -1 }), /can still go back/);
  });

  test(`A delivery sent back in parts ends at nothing, whatever each request says about its VAT, for a business that is ${name}`, only(vat ? 'yes' : 'no'), async () => {
    const { paper, refused, billed, tax } = await start(vat);
    // Seven at 3.33 with VAT is 23.31 and 2.50 VAT. One is 3.33 and 0.36 VAT, and seven times that would be 2.52.
    const { line, amounts } = await billed(paper({ Qty: 7, UnitCost: 3.33, PriceIncludesVat: true, VatRate: right.VatRate ?? 0, ...(vat && { TaxSetting: tax }) }));
    assert.deepEqual(amounts, vat ? [23.31, 2.5, 20.81] : [23.31, 0, 23.31]);
    const back = (more) => paper({ ReturnOf: line, Qty: -1, UnitCost: 3.33, PriceIncludesVat: true, VatRate: right.VatRate ?? 0, ...more });
    await refused(back({ UnitCost: 3.35 }), /3\.33/);
    const parts = [{ VatBack: 99 }, { VatBack: 0 }, { VatBack: -5 }, { UnitCost: 3.34 }, { UnitCost: 3.32 }, { UnitCost: 3.34 }, { UnitCost: 3.34 }];
    const all = [amounts];
    for (const more of parts) all.push((await billed(back(more))).amounts);
    assert.deepEqual([0, 1, 2].map((at) => Math.round(all.reduce((sum, row) => sum + row[at], 0) * 100) + 0), [0, 0, 0], JSON.stringify(all));
    for (const [total, claimed] of all.slice(1)) assert.ok(total === -3.33 && (vat ? [-0.35, -0.36] : [0]).includes(claimed), JSON.stringify(all));
  });
}

test('The delivery screen saves the full bill of a supplier who adds VAT, and goods without VAT on the same paper stay as written', only('yes'), async () => {
  const { run, owed, goods, seller, item, place } = await start(true);
  const rice = await goods({ vat: 'Exempt' });
  const lines = [{ item, qty: 10, unitCost: 56 }, { item: rice, qty: 10, unitCost: 40 }];
  // 560.00 and 67.20 VAT, and rice for 400.00 without VAT: 1,027.20.
  const saved = await run(stock.receiveDelivery, { supplier: seller, location: place, includesVat: false, lines });
  assert.equal(saved.total, 1027.2);
  assert.deepEqual(await owed(), [1027.2]);
});

test('What an older copy of the screens sends is refused with words that say what to do', only('yes'), async () => {
  const { paper, refused, goods, owed } = await start(true);
  // Before 0.3.17 a line did not name the tax setting, and before 0.3.18 goods without VAT were marked as VAT on top.
  await refused(paper({ VatRate: 0.12 }), /^This page is older than the server.*[Cc]lose it and open it again.{1,60}$/);
  await refused(paper({ Item: await goods({ vat: 'Exempt' }) }), /VAT on top.*older than the server: close it and open it again.{1,60}$/);
  assert.deepEqual(await owed(), []);
});

test('The delivery screen of a business that is not registered asks for the cost with VAT in it, and saves that in full', only('no'), async () => {
  const { run, owed, seller, item, place } = await start(false);
  const deliver = (unitCost, includesVat) => run(stock.receiveDelivery, { supplier: seller, location: place, includesVat, lines: [{ item, qty: 10, unitCost }] });
  await refuses(deliver(56, false), /with the VAT in it/);
  assert.equal((await deliver(62.72, true)).total, 627.2);
  assert.deepEqual(await owed(), [627.2]);
});
